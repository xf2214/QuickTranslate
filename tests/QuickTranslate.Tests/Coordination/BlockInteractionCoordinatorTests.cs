using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Coordination;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.Coordination;
using QuickTranslate.Tests.Infrastructure;
using Xunit;

namespace QuickTranslate.Tests.Coordination;

public class BlockInteractionCoordinatorTests
{
    [Fact]
    public async Task DismissedStream_IsCancelledAndLateTimeoutDoesNotShowError()
    {
        var (coord, popup, translator, _, interaction) = StartStreamingBlock();
        using (coord)
        {
            await translator.FirstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var operation = Assert.IsType<BlockInteractionCoordinator.OperationSlot>(coord.CurrentSlot);
            Assert.Equal(operation.Id, popup.StreamingOperationId);
            int oldHideCount = popup.HideAllCount;
            popup.RaiseDismissed(Guid.NewGuid());
            Assert.Same(operation, coord.CurrentSlot);

            popup.RaiseDismissed(operation.Id);
            Assert.True(operation.Token.IsCancellationRequested);
            Assert.Null(coord.CurrentSlot);
            Assert.Equal(AppState.Idle, coord.State);
            Assert.Equal(oldHideCount, popup.HideAllCount);
            translator.FinishWithTimeout.TrySetResult();
            await interaction.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, popup.ShowErrorCount);
        }
    }

    [Fact]
    public async Task BlockDebugLogs_KeepGeometryWithoutRecognizedText()
    {
        var (coord, popup, translator, logs, interaction) = StartStreamingBlock();
        using (coord)
        {
            await translator.FirstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
            translator.FinishWithTimeout.TrySetResult();
            await interaction.WaitAsync(TimeSpan.FromSeconds(3));

            Assert.Contains(logs, entry => entry.Message.StartsWith("BlockSelect:", StringComparison.Ordinal));
            Assert.DoesNotContain(logs, entry => entry.Message.Contains(BlockTextSentinel, StringComparison.Ordinal));
            Assert.Equal(1, popup.ShowErrorCount);
        }
    }

    private const string BlockTextSentinel = "QT_OCR_BLOCK_SYNTHETIC_SENTINEL";

    private static (BlockInteractionCoordinator Coordinator, FakeBlockPopupService Popup,
        StreamingTimeoutRouter Router, List<SpyLogEntry> Logs, Task Interaction) StartStreamingBlock()
    {
        var cursor = new FakeCursorService { CursorPos = new PhysicalPoint(150, 130) };
        var monitors = new FakeMonitorService();
        var region = new PhysicalRect(0, 0, 1200, 720);
        var capture = new FakeScreenCapture { CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, monitors.Primary.Id) };
        var ocr = new FakeOcrEngine();
        var line = new OcrLine(new PhysicalRect(100, 120, 300, 20), Array.Empty<OcrWord>(), BlockTextSentinel);
        var timings = new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        ocr.QueuedResults.Enqueue(new OcrLayoutResult(region, [line], timings, DateTimeOffset.UtcNow));
        var settings = Options.Create(new AppSettings { TargetLanguage = "zh-CN" });
        var retry = new BlockRetryCoordinator(capture, ocr, new DefaultBlockSelector(), monitors, settings);
        var popup = new FakeBlockPopupService();
        var translator = new StreamingTimeoutRouter();
        var logs = new List<SpyLogEntry>();
        var coord = new BlockInteractionCoordinator(cursor, monitors, retry, new FakeOverlayService(), popup,
            translator, settings, new SpyLogger<BlockInteractionCoordinator>(logs), new FakeEscHook());
        return (coord, popup, translator, logs, coord.RunBlockPipelineAsync());
    }

    private sealed class StreamingTimeoutRouter : ITranslationRouter
    {
        public TaskCompletionSource FirstChunkSent { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FinishWithTimeout { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<TranslationResult> TranslateWordAsync(string word, string targetLang, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<TranslationResult> TranslateBlockAsync(string blockText, string targetLang, CancellationToken ct = default)
            => throw new NotSupportedException();

        public async Task<TranslationResult> TranslateBlockStreamAsync(
            string blockText, string targetLang, Action<string>? onChunk = null, CancellationToken ct = default)
        {
            onChunk?.Invoke("first chunk");
            FirstChunkSent.SetResult();
            // Simulate a provider returning a failure concurrently with cancellation.
            using var registration = ct.Register(() => FinishWithTimeout.TrySetResult());
            await FinishWithTimeout.Task.ConfigureAwait(false);
            throw new TranslationException(TranslationErrorCode.Timeout, "Synthetic timeout");
        }
    }

    private static void ForceSetState(BlockInteractionCoordinator coord, AppState state, out BlockInteractionCoordinator.OperationSlot slot)
    {
        slot = new BlockInteractionCoordinator.OperationSlot(Guid.NewGuid(), new CancellationTokenSource(), state);

        var currentField = typeof(BlockInteractionCoordinator).GetField("_current",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(currentField);
        currentField!.SetValue(coord, slot);

        var stateProp = typeof(BlockInteractionCoordinator).GetProperty("State",
            BindingFlags.Instance | BindingFlags.Public);
        Assert.NotNull(stateProp);
        var stateSetMethod = stateProp!.GetSetMethod(true);
        Assert.NotNull(stateSetMethod);
        stateSetMethod!.Invoke(coord, new object[] { state });
    }

    private static BlockInteractionCoordinator CreateBlockCoordinator(
        out FakeCursorService cursor,
        out FakeMonitorService monitors,
        out FakeScreenCapture capture,
        out FakeOcrEngine ocr,
        out FakeBlockSelector blockSelector,
        out FakeOverlayService overlay,
        out FakeBlockPopupService popup,
        out FakeTranslationRouter translator,
        out FakeEscHook escHook)
    {
        cursor = new FakeCursorService();
        monitors = new FakeMonitorService();
        capture = new FakeScreenCapture();
        ocr = new FakeOcrEngine();
        blockSelector = new FakeBlockSelector();
        overlay = new FakeOverlayService();
        popup = new FakeBlockPopupService();
        translator = new FakeTranslationRouter();
        escHook = new FakeEscHook();

        var settings = Options.Create(new AppSettings { TargetLanguage = "zh-CN" });
        var logger = NullLogger<BlockInteractionCoordinator>.Instance;

        var retry = new BlockRetryCoordinator(
            capture: capture,
            ocr: ocr,
            selector: blockSelector,
            monitors: monitors,
            settings: settings);

        return new BlockInteractionCoordinator(
            cursorService: cursor,
            monitorService: monitors,
            retryCoordinator: retry,
            overlayService: overlay,
            popupService: popup,
            translationRouter: translator,
            settings: settings,
            logger: logger,
            escHook: escHook);
    }

    [Fact]
    public async Task Setup_FakeBlockPipeline_RunsCorrect()
    {
        var coord = CreateBlockCoordinator(
            out var cursor, out var monitors, out var capture,
            out var ocr, out var blockSelector, out var overlay,
            out var popup, out var translator, out _);

        coord.Start();

        var stateHistory = new List<AppState>();
        var ctsCaptured = new CancellationTokenSource();

        blockSelector.SelectFunc = (o, p, opts) =>
        {
            return new BlockSelectionResult(
                BlockText: "Hello block text",
                UnionBox: new PhysicalRect(100, 100, 300, 80),
                SelectedLines: new[] { new OcrLine(new PhysicalRect(100, 100, 200, 30), Array.Empty<OcrWord>(), "Hello", 0) },
                Kind: SelectionKind.Block,
                OperationId: Guid.NewGuid(),
                NoBlockFound: false);
        };

        var runTask = Task.Run(() => coord.RunBlockPipeline());
        await Task.Delay(20);

        var frame = FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 1200, 720), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1"));
        capture.CaptureAroundTcs.SetResult(frame);
        await Task.Delay(20);

        var ocrResult = FakeOcrEngine.CreateResult(new PhysicalRect(0, 0, 1200, 720));
        ocr.RecognizeTcs.SetResult(ocrResult);
        await Task.Delay(40);

        var transResult = FakeTranslationRouter.CreateResult("Hello block text", "zh-CN");
        translator.TranslateBlockTcs.SetResult(transResult);
        // 协调器在弹结果前保证选定框至少可见 250ms，需等待其完成
        await Task.Delay(400);

        Assert.Equal(1, overlay.ShowTotalCount);
        Assert.Equal(1, popup.ShowCount);
    }

    [Fact]
    public async Task EscPress_InDisplaying_ClearsOverlayAndPopup()
    {
        var coord = CreateBlockCoordinator(
            out _, out _, out _, out _, out _,
            out var overlay, out var popup, out _, out var escHook);

        coord.Start();

        ForceSetState(coord, AppState.Displaying, out var slot);

        Assert.Equal(AppState.Displaying, coord.State);
        Assert.False(slot.Cts.IsCancellationRequested);

        escHook.RaiseEscPressed();
        await Task.Delay(50);

        Assert.Equal(AppState.Idle, coord.State);
        Assert.True(slot.Cts.IsCancellationRequested);
        Assert.True(overlay.HideAllCount >= 1);
        Assert.True(popup.HideAllCount >= 1);

        slot.Cts.Dispose();
    }

    [Fact]
    public async Task NewHotkey_CancelsPrevious_InOcrStage()
    {
        var coord = CreateBlockCoordinator(
            out _, out _, out var capture, out var ocr, out _,
            out _, out _, out var translator, out _);

        coord.Start();

        var firstRun = Task.Run(() => coord.RunBlockPipeline());
        await Task.Delay(20);

        var frame1 = FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 1200, 720), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1"));
        capture.CaptureAroundTcs.SetResult(frame1);
        await Task.Delay(20);

        var slot1 = coord.CurrentSlot;
        Assert.NotNull(slot1);

        var capture2 = new FakeScreenCapture();
        var ocr2 = new FakeOcrEngine();
        var blockSelector2 = new FakeBlockSelector();
        var overlay2 = new FakeOverlayService();
        var popup2 = new FakeBlockPopupService();
        var translator2 = new FakeTranslationRouter();
        var escHook2 = new FakeEscHook();
        var cursor2 = new FakeCursorService();
        var monitors2 = new FakeMonitorService();
        var settings = Options.Create(new AppSettings { TargetLanguage = "zh-CN" });
        var logger = NullLogger<BlockInteractionCoordinator>.Instance;
        var retry2 = new BlockRetryCoordinator(capture2, ocr2, blockSelector2, monitors2, settings);

        var coord2 = new BlockInteractionCoordinator(
            cursor2, monitors2, retry2, overlay2, popup2, translator2, settings, logger, escHook2);
        coord2.Start();

        var run1 = Task.Run(() => coord2.RunBlockPipeline());
        await Task.Delay(15);
        capture2.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 1200, 720), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1")));
        await Task.Delay(15);
        var firstSlot = coord2.CurrentSlot;
        Assert.NotNull(firstSlot);

        var run2 = Task.Run(() => coord2.RunBlockPipeline());
        await Task.Delay(20);

        Assert.True(firstSlot!.Cts.IsCancellationRequested,
            "First operation CT should be cancelled by second hotkey");

        Assert.NotSame(firstSlot, coord2.CurrentSlot);
    }
}
