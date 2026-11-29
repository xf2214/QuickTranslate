using QuickTranslate.App.Coordination;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.Coordination;
using Xunit;

namespace QuickTranslate.Tests.Coordination;

public class CancelRaceTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SwitchingModes_CancelsActiveOperation(bool hold, bool rectangleDrag)
    {
        var session = new InteractionSession();
        var settings = Options.Create(new AppSettings { EnableDragSelection = rectangleDrag });
        var lifecycle = new FakeAppLifecycle();
        var broker = new FakeHotkeyBroker();
        var cursor = new FakeCursorService();
        var monitors = new FakeMonitorService();
        var capture = new FakeScreenCapture();
        var ocr = new FakeOcrEngine();
        var overlay = new FakeOverlayService();
        var router = new FakeTranslationRouter();
        var word = new WordInteractionCoordinator(lifecycle, broker, cursor, monitors, capture, ocr,
            new FakeWordSelector(), overlay, router, new FakePopupService(), settings,
            NullLogger<WordInteractionCoordinator>.Instance, session: session);
        var retry = new BlockRetryCoordinator(capture, ocr, new FakeBlockSelector(), monitors, settings);
        using var block = new BlockInteractionCoordinator(cursor, monitors, retry, overlay,
            new FakeBlockPopupService(), router, settings, NullLogger<BlockInteractionCoordinator>.Instance,
            new FakeEscHook(), hotkeyBroker: broker, session: session);

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        var oldWord = word.CurrentSlot!;
        if (hold) broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        else block.RunBlockPipeline();

        Assert.True(oldWord.Token.IsCancellationRequested);
        Assert.Null(word.CurrentSlot);
        var oldBlock = block.CurrentSlot!;
        broker.RaiseHotkeyFired(HotkeyEventType.Word);

        Assert.True(oldBlock.Token.IsCancellationRequested);
        Assert.Null(block.CurrentSlot);
        Assert.Equal(AppState.Capturing, word.State);
        word.CancelAll(returnIdle: true);
        capture.CaptureAroundTcs.TrySetCanceled();
    }

    [Fact]
    public async Task SupersededWordCancellation_DoesNotClearReplacementPreview()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _, out var capture, out var ocr, out _,
            out var overlay, out _, out var popup);
        var region = new PhysicalRect(0, 0, 720, 320);
        var monitor = new MonitorId(new IntPtr(1), @"\\.\DISPLAY1");
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(region, monitor));
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(region, monitor));
        ocr.IgnoreCancellation = true;
        var firstOcr = ocr.RecognizeTcs;

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        var firstSlot = coord.CurrentSlot!;
        Assert.Equal(AppState.Ocr, coord.State);

        ocr.RecognizeTcs = new();
        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        Assert.True(firstSlot.Cts.IsCancellationRequested);
        Assert.Equal(2, overlay.PreviewShowCount);
        int overlayHides = overlay.HideAllCount;
        int popupHides = popup.HideAllCount;

        firstOcr.SetCanceled();
        await Task.Delay(50);

        Assert.Equal(overlayHides, overlay.HideAllCount);
        Assert.Equal(popupHides, popup.HideAllCount);
        Assert.Equal(AppState.Ocr, coord.State);
        coord.CancelAll(returnIdle: true);
        ocr.RecognizeTcs.TrySetCanceled();
    }

    [Fact]
    public async Task Case1_NewHotkeyDuringOcr_SuppressesOldOverlay()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out _,
            out var overlay, out var translator, out var popup);

        var firstCaptureDone = new TaskCompletionSource<ScreenFrame>();
        capture.CaptureAroundTcs = firstCaptureDone;
        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);

        firstCaptureDone.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 720, 320), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1")));
        await Task.Delay(30);

        Assert.Equal(AppState.Ocr, coord.State);
        var firstOcrTcs = ocr.RecognizeTcs;
        var firstSlot = coord.CurrentSlot;
        Assert.NotNull(firstSlot);

        var secondCaptureDone = new TaskCompletionSource<ScreenFrame>();
        capture.CaptureAroundTcs = secondCaptureDone;
        var secondOcrTcs = new TaskCompletionSource<OcrLayoutResult>();
        ocr.RecognizeTcs = secondOcrTcs;
        var secondTransTcs = new TaskCompletionSource<TranslationResult>();
        translator.TranslateWordTcs = secondTransTcs;

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);

        Assert.True(firstSlot!.Cts.IsCancellationRequested);

        secondCaptureDone.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 720, 320), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1")));
        await Task.Delay(30);

        firstOcrTcs.SetResult(FakeOcrEngine.CreateResult(new PhysicalRect(0, 0, 720, 320)));
        await Task.Delay(50);

        Assert.Equal(0, overlay.SelectionShowCount);

        secondOcrTcs.SetResult(FakeOcrEngine.CreateResult(new PhysicalRect(0, 0, 720, 320)));
        await Task.Delay(80);

        Assert.Equal(AppState.Translating, coord.State);
        Assert.Equal(1, overlay.SelectionShowCount);

        secondTransTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
        // 协调器在弹结果前保证选定框至少可见 250ms，需等待其完成
        await Task.Delay(400);

        Assert.Equal(AppState.Displaying, coord.State);
        Assert.Equal(1, overlay.SelectionShowCount);
        Assert.Equal(1, popup.ShowCount);
    }

    [Fact]
    public async Task Case2_NewHotkeyDuringTranslating_SuppressesOldPopup()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out _,
            out var overlay, out var translator, out var popup);

        var firstCaptureDone = new TaskCompletionSource<ScreenFrame>();
        capture.CaptureAroundTcs = firstCaptureDone;
        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(20);

        firstCaptureDone.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 720, 320), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1")));
        await Task.Delay(20);

        var firstOcrDone = ocr.RecognizeTcs;
        firstOcrDone.SetResult(FakeOcrEngine.CreateResult(new PhysicalRect(0, 0, 720, 320)));
        await Task.Delay(80);

        Assert.Equal(AppState.Translating, coord.State);
        Assert.Equal(1, overlay.SelectionShowCount);
        var firstTransTcs = translator.TranslateWordTcs;
        var firstSlot = coord.CurrentSlot;
        Assert.NotNull(firstSlot);

        var secondCaptureDone = new TaskCompletionSource<ScreenFrame>();
        capture.CaptureAroundTcs = secondCaptureDone;
        var secondOcrDone = new TaskCompletionSource<OcrLayoutResult>();
        ocr.RecognizeTcs = secondOcrDone;
        var secondTransDone = new TaskCompletionSource<TranslationResult>();
        translator.TranslateWordTcs = secondTransDone;

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);

        Assert.True(firstSlot!.Cts.IsCancellationRequested);

        secondCaptureDone.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 720, 320), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1")));
        await Task.Delay(30);

        firstTransTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
        await Task.Delay(50);

        Assert.Equal(0, popup.ShowCount);

        secondOcrDone.SetResult(FakeOcrEngine.CreateResult(new PhysicalRect(0, 0, 720, 320)));
        await Task.Delay(80);

        Assert.Equal(AppState.Translating, coord.State);
        Assert.Equal(2, overlay.SelectionShowCount);

        secondTransDone.SetResult(FakeTranslationRouter.CreateResult("hello2", "zh-CN"));
        // 协调器在弹结果前保证选定框至少可见 250ms，需等待其完成
        await Task.Delay(400);

        Assert.Equal(AppState.Displaying, coord.State);
        Assert.Equal(1, popup.ShowCount);
    }
}
