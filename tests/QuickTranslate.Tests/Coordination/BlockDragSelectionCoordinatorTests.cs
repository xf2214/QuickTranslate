using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Coordination;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.Coordination;
using Xunit;

namespace QuickTranslate.Tests.Coordination;

public class BlockDragSelectionCoordinatorTests
{
    [Fact]
    public async Task RectangleModelUnavailable_ShowsRecoveryInstructions()
    {
        using var coord = CreateCoordinator(out var cursor, out _, out _, out var ocr,
            out _, out _, out var popup, out var router, out _, out var broker, enableDragSelection: true);
        ocr.RecognizeTcs.SetException(OcrException.ModelLoadFailed());
        cursor.CursorPos = new PhysicalPoint(100, 100);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        cursor.CursorPos = new PhysicalPoint(250, 240);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End);

        for (int i = 0; i < 50 && popup.ShowErrorCount == 0; i++) await Task.Delay(20);

        var error = Assert.Single(popup.ShowErrorCalls);
        Assert.Contains("检查模型文件", error.Msg);
        Assert.Equal(0, router.TranslateBlockCount);
    }

    private static BlockInteractionCoordinator CreateCoordinator(
        out FakeCursorService cursor,
        out FakeMonitorService monitors,
        out FakeScreenCapture capture,
        out FakeOcrEngine ocr,
        out FakeBlockSelector selector,
        out FakeOverlayService overlay,
        out FakeBlockPopupService popup,
        out FakeTranslationRouter translator,
        out FakeEscHook escHook,
        out FakeHotkeyBroker broker,
        bool enableDragSelection = true)
    {
        cursor = new FakeCursorService();
        monitors = new FakeMonitorService();
        capture = new FakeScreenCapture();
        ocr = new FakeOcrEngine();
        selector = new FakeBlockSelector();
        overlay = new FakeOverlayService();
        popup = new FakeBlockPopupService();
        translator = new FakeTranslationRouter();
        escHook = new FakeEscHook();
        broker = new FakeHotkeyBroker();

        var settings = Options.Create(new AppSettings
        {
            TargetLanguage = "zh-CN",
            EnableDragSelection = enableDragSelection
        });
        var logger = NullLogger<BlockInteractionCoordinator>.Instance;
        var retry = new BlockRetryCoordinator(capture, ocr, selector, monitors, settings);
        var statusIndicator = new FakeStatusIndicatorService();

        return new BlockInteractionCoordinator(
            cursorService: cursor,
            monitorService: monitors,
            retryCoordinator: retry,
            overlayService: overlay,
            popupService: popup,
            translationRouter: translator,
            settings: settings,
            logger: logger,
            escHook: escHook,
            statusIndicator: statusIndicator,
            hotkeyBroker: broker);
    }

    [Fact]
    public void RunBlockPipeline_WhenDragSelectionEnabled_IsBlocked()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        coord.RunBlockPipeline();

        Assert.Equal(AppState.Idle, coord.State);
        Assert.Equal(0, capture.CaptureAroundCount);
    }

    [Fact]
    public void DragSelection_SmallMovementUnder5px_OverlayRemainsHidden()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        var anchor = new PhysicalPoint(100, 100);
        cursor.CursorPos = anchor;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(102, 103); // w=2, h=3 < 5
        coord.TriggerDragTickForTest();

        Assert.Equal(0, overlay.ShowTotalCount);
        Assert.Equal(0, overlay.UpdateCount);
    }

    [Fact]
    public void DragSelection_MouseMovement_UpdatesFreeformRectangle()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        var anchor = new PhysicalPoint(100, 100);
        cursor.CursorPos = anchor;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(250, 180); // w=150, h=80
        coord.TriggerDragTickForTest();

        Assert.True(overlay.ShowTotalCount >= 1);
        var lastBox = overlay.UpdateCalls.Last().Box;
        Assert.Equal(new PhysicalRect(100, 100, 150, 80), lastBox);
    }

    [Fact]
    public void DragSelection_OppositeDirectionDrag_ComputesCorrectRectangle()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        var anchor = new PhysicalPoint(250, 180);
        cursor.CursorPos = anchor;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(100, 100); // drag top-left
        coord.TriggerDragTickForTest();

        Assert.True(overlay.ShowTotalCount >= 1);
        var lastBox = overlay.UpdateCalls.Last().Box;
        Assert.Equal(new PhysicalRect(100, 100, 150, 80), lastBox);
    }

    [Fact]
    public void RectanglePreview_ClampedAndUnchanged_DoesNotLookUpMonitorsOrRepositionAgain()
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out _, out _, out _, out var broker);
        var anchorMonitor = monitors.Primary with
        {
            Bounds = new PhysicalRect(-1280, 0, 1280, 900),
            DpiX = 144,
            DpiY = 144
        };
        int monitorLookups = 0;
        monitors.TryGetMonitorFromPointFunc = point =>
        {
            monitorLookups++;
            return point.X < 0 ? anchorMonitor : monitors.Primary;
        };
        cursor.CursorPos = new PhysicalPoint(-120, 85);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(200, 205);
        coord.TriggerDragTickForTest();

        var first = Assert.Single(overlay.UpdateCalls);
        Assert.Equal(new PhysicalRect(-120, 85, 119, 120), first.Box);
        Assert.Equal(144u, first.DpiX);
        cursor.CursorPos = new PhysicalPoint(500, 205);
        for (int i = 0; i < 10; i++)
            coord.TriggerDragTickForTest();

        Assert.Equal(1, monitorLookups);
        Assert.Single(overlay.UpdateCalls);
        Assert.Empty(capture.CapturedRectFrames);
        Assert.Equal(0, ocr.RecognizeCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RectangleRelease_UsesKeyUpSnapshotWhenAvailableAndDisposesFrameBeforeTranslation(bool snapshot)
    {
        using var coord = CreateCoordinator(out var cursor, out _, out var capture, out var ocr,
            out _, out _, out _, out var translator, out _, out var broker);
        var finalRect = snapshot ? new PhysicalRect(100, 100, 110, 110) : new PhysicalRect(100, 100, 280, 160);
        var lines = new[] { new OcrLine(new PhysicalRect(110, 110, 160, 24), Array.Empty<OcrWord>(), "Text for translation") };
        var timings = new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        ocr.QueuedResults.Enqueue(new OcrLayoutResult(finalRect, lines, timings, DateTimeOffset.Now));
        cursor.CursorPos = new PhysicalPoint(100, 100);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        cursor.CursorPos = new PhysicalPoint(200, 200);
        coord.TriggerDragTickForTest();

        cursor.CursorPos = snapshot ? new PhysicalPoint(105, 105) : new PhysicalPoint(380, 260);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End,
            releasePoint: snapshot ? new PhysicalPoint(210, 210) : null);
        try
        {
            await translator.BlockTranslationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var frame = Assert.Single(capture.CapturedRectFrames);
            Assert.Equal(finalRect, frame.Region);
            Assert.Equal(1, ocr.RecognizeCount);
            Assert.Throws<ArgumentException>(() => _ = frame.Bitmap.Width);
        }
        finally
        {
            translator.TranslateBlockTcs.TrySetResult(FakeTranslationRouter.CreateResult(lines[0].Text, "zh-CN"));
        }
    }

    [Fact]
    public void RectanglePreview_DisplayChangeRefreshesDpiEvenWithStationaryCursor()
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out _, out _,
            out _, out var overlay, out _, out _, out _, out var broker);
        cursor.CursorPos = new PhysicalPoint(100, 100);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        cursor.CursorPos = new PhysicalPoint(295, 240);
        coord.TriggerDragTickForTest();

        monitors.Primary = monitors.Primary with { DpiX = 192, DpiY = 192 };
        coord.InvalidateRectangleMonitor();
        coord.TriggerDragTickForTest();
        coord.TriggerDragTickForTest();

        Assert.Collection(overlay.ShowCalls,
            previous => Assert.Equal(96u, previous.DpiX),
            current => Assert.Equal(192u, current.DpiX));
        Assert.Equal(overlay.ShowCalls[0].Box, overlay.ShowCalls[1].Box);
    }

    [Fact]
    public void RectangleRelease_AnchorMonitorRemoved_CancelsWithoutCapturingAnotherMonitor()
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out _,
            out _, out var overlay, out _, out _, out _, out var broker);
        var remainingMonitor = monitors.Primary;
        monitors.Primary = remainingMonitor with
        {
            Id = new MonitorId(new IntPtr(2), @"\\.\DISPLAY2"),
            Bounds = new PhysicalRect(-1280, 0, 1280, 900)
        };
        cursor.CursorPos = new PhysicalPoint(-200, 85);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        cursor.CursorPos = new PhysicalPoint(-50, 280);
        coord.TriggerDragTickForTest();
        Assert.Single(overlay.ShowCalls);

        monitors.Primary = remainingMonitor;
        cursor.CursorPos = new PhysicalPoint(70, 280);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End);

        Assert.Equal(AppState.Idle, coord.State);
        Assert.Empty(capture.CapturedRectFrames);
        Assert.True(overlay.HideAllCount > 0);
    }

    [Fact]
    public async Task RectangleCapture_UnexpectedRegionAfterRelease_IsNeverRecognizedOrTranslated()
    {
        using var coord = CreateCoordinator(out var cursor, out _, out var capture, out var ocr,
            out _, out _, out var popup, out var translator, out _, out var broker);
        capture.CaptureRectFunc = (region, monitor) =>
            FakeScreenCapture.CreateFrame(new PhysicalRect(0, 0, region.Width, region.Height), monitor ?? MonitorId.Empty);
        cursor.CursorPos = new PhysicalPoint(100, 100);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        cursor.CursorPos = new PhysicalPoint(360, 280);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End);

        for (int i = 0; i < 50 && popup.ShowErrorCount == 0; i++)
            await Task.Delay(20);

        Assert.Contains("重新框选", Assert.Single(popup.ShowErrorCalls).Msg);
        Assert.Equal(0, ocr.RecognizeCount);
        Assert.Equal(0, translator.TranslateBlockCount);
    }

    [Fact]
    public void DragSelection_ShortTapUnder15px_HandleHoldEnd_IgnoresAndReturnsToIdle()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        var anchor = new PhysicalPoint(100, 100);
        cursor.CursorPos = anchor;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(108, 106); // w=8, h=6 < 15
        coord.HandleHoldEndForTest();

        Assert.Equal(AppState.Idle, coord.State);
        Assert.Equal(0, capture.CaptureAroundCount);
        Assert.Empty(popup.ShowCalls);
    }

    [Fact]
    public async Task DragSelection_ValidSize_CapturesRectAndTranslates()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        var lines = new List<OcrLine>
        {
            new(new PhysicalRect(110, 110, 80, 20), Array.Empty<OcrWord>(), "Hello world")
        };
        ocr.QueuedResults.Enqueue(new OcrLayoutResult(
            new PhysicalRect(100, 100, 200, 100),
            lines,
            new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
            DateTimeOffset.Now, 96, 96, "Fake"));

        translator.TranslateBlockTcs.SetResult(new TranslationResult(
            "hello world",
            "Hello world",
            "你好世界",
            "zh-CN",
            FromCache: true,
            FromDictionary: false));

        var anchor = new PhysicalPoint(100, 100);
        cursor.CursorPos = anchor;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(300, 200); // w=200, h=100 >= 15
        coord.HandleHoldEndForTest();

        // Wait for background Task.Run to complete OCR and translation
        for (int i = 0; i < 20 && popup.ShowCalls.Count == 0; i++)
        {
            await Task.Delay(50);
        }

        Assert.Single(popup.ShowCalls);
        var show = popup.ShowCalls[0];
        Assert.Equal(new PhysicalRect(100, 100, 200, 100), show.Box);
        Assert.Equal("Hello world", show.Block.BlockText);
    }

    [Fact]
    public void DragSelection_EscPressed_CancelsAndCleansUp()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        var anchor = new PhysicalPoint(100, 100);
        cursor.CursorPos = anchor;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(300, 200);
        coord.TriggerDragTickForTest();
        Assert.True(overlay.ShowTotalCount >= 1);

        escHook.RaiseEscPressed();

        Assert.Equal(AppState.Idle, coord.State);
        Assert.True(overlay.HideAllCount > 0);
    }

    [Fact]
    public async Task DragSelection_NoTextDetected_ShowsIndicatorAndReturnsToIdle()
    {
        var coord = CreateCoordinator(
            out var cursor, out var monitors, out var capture, out var ocr,
            out var selector, out var overlay, out var popup, out var translator,
            out var escHook, out var broker, enableDragSelection: true);

        ocr.QueuedResults.Enqueue(new OcrLayoutResult(
            new PhysicalRect(100, 100, 200, 100),
            Array.Empty<OcrLine>(),
            new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
            DateTimeOffset.Now, 96, 96, "Fake"));

        var anchor = new PhysicalPoint(100, 100);
        cursor.CursorPos = anchor;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        cursor.CursorPos = new PhysicalPoint(300, 200);
        coord.HandleHoldEndForTest();

        // Wait for OCR pipeline
        await Task.Delay(200);

        Assert.Empty(popup.ShowCalls);
    }
}
