using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Coordination;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using Xunit;

namespace QuickTranslate.Tests.Coordination;

public class BlockDragCoordinatorTests
{
    [Theory]
    [InlineData("release")]
    [InlineData("timer")]
    [InlineData("tap")]
    public async Task BlockInputReturnsWhileWarmOcrIsExecuting(string entryPoint)
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out _, out _, out var translator, out var esc, out var broker);
        var region = new PhysicalRect(0, 120, 1200, 720);
        var anchor = new PhysicalPoint(50, 480);
        var line = MakeLine(10, 470, 200, 20, "synthetic anchor");
        var layout = FakeOcrEngine.CreateResult(region) with { Lines = [line] };
        var release = new PhysicalPoint(50, 870);
        var enteredRecognition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRecognition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inputReturned = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, monitors.Primary.Id);
        ocr.BeforeRecognition = () =>
        {
            enteredRecognition.TrySetResult();
            allowRecognition.Task.GetAwaiter().GetResult();
        };

        if (entryPoint != "tap")
        {
            coord.SetDragStateForTest(layout, anchor, line.Box, monitors.Primary.Id, 96, 96);
            coord.HandleHoldStartForTest(anchor);
        }
        cursor.CursorPos = entryPoint == "tap" ? anchor : release;

        var input = Task.Run(() =>
        {
            if (entryPoint == "release")
                broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End, releasePoint: release);
            var operation = entryPoint switch
            {
                "tap" => coord.RunBlockPipelineAsync(),
                "timer" => coord.TriggerDragTickAsync(),
                _ => Task.CompletedTask
            };
            inputReturned.TrySetResult(operation);
        });

        try
        {
            await enteredRecognition.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await inputReturned.Task.WaitAsync(TimeSpan.FromSeconds(2));
            esc.RaiseEscPressed();
            Assert.True(ocr.LastRecognitionToken.IsCancellationRequested);
            Assert.Equal(AppState.Idle, coord.State);
        }
        finally
        {
            allowRecognition.TrySetResult();
            ocr.RecognizeTcs.TrySetResult(layout);
            await input.WaitAsync(TimeSpan.FromSeconds(5));
            esc.RaiseEscPressed();
            await (await inputReturned.Task.WaitAsync(TimeSpan.FromSeconds(5))).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(0, translator.TranslateBlockCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HoldReleaseBeforeOcrCompletes_UsesFrozenCursorAndKeepsSameOperation(bool hasReleaseSnapshot)
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out _, out var translator, out _, out var broker);
        var region = new PhysicalRect(0, 0, 1200, 720);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, monitors.Primary.Id);
        cursor.CursorPos = new PhysicalPoint(50, 110);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var slot = Assert.IsType<BlockInteractionCoordinator.OperationSlot>(coord.CurrentSlot);

        var releasePoint = new PhysicalPoint(50, 145);
        cursor.CursorPos = hasReleaseSnapshot ? new PhysicalPoint(50, 500) : releasePoint;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End, releasePoint: hasReleaseSnapshot ? releasePoint : null);

        Assert.Same(slot, coord.CurrentSlot);
        Assert.False(slot.Token.IsCancellationRequested);
        Assert.Equal(0, translator.TranslateBlockCount);
        var previewUpdates = overlay.UpdateCount;

        cursor.CursorPos = new PhysicalPoint(50, 500);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End);
        await coord.TriggerDragTickAsync();
        Assert.Equal(previewUpdates, overlay.UpdateCount);

        var timings = new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        ocr.RecognizeTcs.SetResult(new OcrLayoutResult(region, Create5Lines(), timings, DateTimeOffset.UtcNow));
        try
        {
            await translator.BlockTranslationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Same(slot, coord.CurrentSlot);
            Assert.Equal(1, translator.TranslateBlockCount);
            Assert.Equal(new PhysicalRect(10, 100, 200, 60), overlay.ShowCalls.Last().Box);
            Assert.Equal(previewUpdates, overlay.UpdateCount);
        }
        finally
        {
            translator.TranslateBlockTcs.TrySetCanceled();
        }
    }

    [Fact]
    public async Task CrossMonitorHoldRelease_UsesSourceMonitorAndFrozenCursorForTranslation()
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out var popup, out var translator, out _, out var broker);
        var source = monitors.Primary with { DpiX = 120, DpiY = 120 };
        var otherBounds = new PhysicalRect(1920, 0, 2560, 1440);
        var other = new MonitorInfo(new MonitorId(new IntPtr(2), "Secondary"), "Secondary",
            otherBounds, otherBounds, 144, 144, false);
        monitors.TryGetMonitorFromPointFunc = point => source.Bounds.Contains(point) ? source : other;
        var region = new PhysicalRect(720, 0, 1200, 720);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, source.Id);
        var lines = new[]
        {
            MakeLine(1700, 172, 190, 18, "anchor"),
            MakeLine(1700, 200, 190, 18, "second"),
            MakeLine(1700, 230, 190, 18, "third")
        };
        cursor.CursorPos = new PhysicalPoint(1800, 180);
        cursor.OutMonitorId = source.Id;
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cursor.CursorPos = new PhysicalPoint(1940, 237);
        cursor.OutMonitorId = other.Id;
        await coord.TriggerDragTickAsync();
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End, releasePoint: new PhysicalPoint(1940, 208));
        translator.TranslateBlockTcs.SetResult(FakeTranslationRouter.CreateResult("result", "zh-CN") with { FromCache = true });
        ocr.RecognizeTcs.SetResult(FakeOcrEngine.CreateResult(region) with { Lines = lines });

        await translator.BlockTranslationStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 100 && popup.ShowCalls.Count == 0; i++) await Task.Delay(10);

        var request = Assert.Single(popup.ShowCalls);
        Assert.Equal("anchor\nsecond", request.Block.BlockText);
        Assert.Equal(new PhysicalRect(1700, 172, 190, 46), request.Box);
        Assert.Equal((source.Id, 120u, 120u), (request.Monitor, request.DpiX, request.DpiY));
        var finalOverlay = overlay.ShowCalls.Last();
        Assert.Equal((request.Box, source.Id, 120u, 120u),
            (finalOverlay.Box, finalOverlay.Monitor, finalOverlay.DpiX, finalOverlay.DpiY));
    }

    [Fact]
    public async Task PendingLineDragPreviewStaysInsideSourceMonitorAtScreenEdge()
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out _, out _, out var esc, out var broker);
        var source = monitors.Primary;
        var otherBounds = new PhysicalRect(1920, 0, 2560, 1440);
        var other = new MonitorInfo(new MonitorId(new IntPtr(2), "Secondary"), "Secondary",
            otherBounds, otherBounds, 144, 144, false);
        monitors.TryGetMonitorFromPointFunc = point => source.Bounds.Contains(point) ? source : other;
        var region = new PhysicalRect(720, 0, 1200, 720);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, source.Id);
        cursor.CursorPos = new PhysicalPoint(1915, 100);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        cursor.CursorPos = new PhysicalPoint(1970, 140);
        cursor.OutMonitorId = other.Id;
        await coord.TriggerDragTickAsync();
        esc.RaiseEscPressed();

        Assert.Equal(2, overlay.UpdateCalls.Count);
        Assert.All(overlay.UpdateCalls, update =>
        {
            Assert.Equal((source.Id, 96u, 96u), (update.Monitor, update.DpiX, update.DpiY));
            Assert.True(update.Box.Right <= source.Bounds.Right);
            Assert.False(update.Box.IsEmpty);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LineDragDiscardsCaptureFromADifferentMonitor(bool duringExpansion)
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out var popup, out var translator, out _, out var broker);
        var source = monitors.Primary.Id;
        var other = new MonitorId(new IntPtr(2), "Replacement");
        var anchor = new PhysicalPoint(50, 480);
        var region = new PhysicalRect(0, 120, 1200, 720);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, other);
        cursor.CursorPos = anchor;

        if (duringExpansion)
        {
            var line = MakeLine(10, 470, 200, 20, "anchor");
            var layout = FakeOcrEngine.CreateResult(region) with { Lines = [line] };
            coord.SetDragStateForTest(layout, anchor, line.Box, source, 96, 96);
            coord.HandleHoldStartForTest(anchor);
            cursor.CursorPos = new PhysicalPoint(50, 870);
            await coord.TriggerDragTickAsync();
        }
        else
        {
            broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
            for (int i = 0; i < 100 && coord.State != AppState.Idle; i++) await Task.Delay(10);
        }

        Assert.Equal(AppState.Idle, coord.State);
        Assert.Equal(0, ocr.RecognizeCount);
        Assert.Equal(0, translator.TranslateBlockCount);
        Assert.True(overlay.HideAllCount > 0);
        Assert.Contains("显示区域已变化", Assert.Single(popup.ShowErrorCalls).Msg, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlyRelease_EmptyOrFailedRecognitionReturnsToIdle(bool recognitionFailed)
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out var popup, out var translator, out _, out var broker);
        var region = new PhysicalRect(0, 0, 1200, 720);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, monitors.Primary.Id);
        cursor.CursorPos = new PhysicalPoint(50, 110);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cursor.CursorPos = new PhysicalPoint(50, 145);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End);
        Assert.NotNull(coord.CurrentSlot);

        if (recognitionFailed)
            ocr.RecognizeTcs.SetException(OcrException.ModelLoadFailed());
        else
            ocr.RecognizeTcs.SetResult(FakeOcrEngine.CreateResult(region));

        for (int i = 0; i < 100 && coord.State != AppState.Idle; i++) await Task.Delay(20);

        Assert.Equal(AppState.Idle, coord.State);
        Assert.True(overlay.HideAllCount > 0);
        Assert.Equal(recognitionFailed ? 1 : 0, popup.ShowErrorCount);
        Assert.Equal(0, translator.TranslateBlockCount);
    }

    [Fact]
    public async Task EscapeAfterEarlyRelease_CancelsTheWaitingOperation()
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out _, out var translator, out var escHook, out var broker);
        var region = new PhysicalRect(0, 0, 1200, 720);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, monitors.Primary.Id);
        cursor.CursorPos = new PhysicalPoint(50, 110);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);
        await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var slot = Assert.IsType<BlockInteractionCoordinator.OperationSlot>(coord.CurrentSlot);
        cursor.CursorPos = new PhysicalPoint(50, 145);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End);
        Assert.Same(slot, coord.CurrentSlot);

        escHook.RaiseEscPressed();

        Assert.True(ocr.LastRecognitionToken.IsCancellationRequested);
        Assert.Null(coord.CurrentSlot);
        Assert.Equal(AppState.Idle, coord.State);
        Assert.True(overlay.HideAllCount > 0);
        Assert.Equal(0, translator.TranslateBlockCount);
    }

    [Fact]
    public async Task EscapeWhileExpandingDrag_DoesNotRestoreOverlay()
    {
        using var coord = CreateCoordinator(out var cursor, out _, out var capture, out var ocr,
            out _, out var overlay, out _, out _, out var escHook, out _);
        var monitor = new MonitorId(new IntPtr(1), @"\\.\DISPLAY1");
        var lines = new[] { MakeLine(10, 660, 200, 20, "anchor"), MakeLine(10, 690, 200, 20, "line two") };
        var timings = new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        var region = new PhysicalRect(0, 0, 1200, 720);
        var anchor = new PhysicalPoint(50, 670);
        coord.SetDragStateForTest(new OcrLayoutResult(region, lines, timings, DateTimeOffset.Now),
            anchor, lines[0].Box, monitor, 96, 96);
        coord.HandleHoldStartForTest(anchor);
        cursor.CursorPos = new PhysicalPoint(50, 750);
        var expandedRegion = new PhysicalRect(0, 0, 1200, 1200);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(expandedRegion, monitor);
        ocr.IgnoreCancellation = true;
        var expansion = coord.TriggerDragTickAsync();
        await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, capture.CaptureAroundCount);
        Assert.Equal(1, ocr.RecognizeCount);
        escHook.RaiseEscPressed();
        int updates = overlay.UpdateCount;

        var expandedLines = lines.Append(MakeLine(10, 720, 200, 20, "expanded")).ToList();
        ocr.RecognizeTcs.TrySetResult(new OcrLayoutResult(expandedRegion, expandedLines, timings, DateTimeOffset.Now));
        await expansion.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(updates, overlay.UpdateCount);
        Assert.Equal(AppState.Idle, coord.State);
        Assert.True(ocr.LastRecognitionToken.IsCancellationRequested);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    public async Task ReleaseBeyondInitialCapture_WaitsForExpansionAndRetainsInitialRowsOnFailure(
        bool upward, bool timerTicked, bool expansionFailed)
    {
        using var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr,
            out _, out var overlay, out var popup, out var translator, out _, out var broker);
        var initial = new PhysicalRect(0, 120, 1200, 720);
        var expanded = new PhysicalRect(0, 0, 1200, 1080);
        var anchor = new PhysicalPoint(50, 480);
        var release = new PhysicalPoint(50, upward ? 90 : 870);
        var anchorLine = MakeLine(10, 470, 200, 20, "anchor");
        var newLine = MakeLine(10, upward ? 90 : 870, 200, 20, "expanded");
        var timings = new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero);
        coord.SetDragStateForTest(new OcrLayoutResult(initial, new[] { anchorLine }, timings, DateTimeOffset.UtcNow),
            anchor, anchorLine.Box, monitors.Primary.Id, 96, 96);
        coord.HandleHoldStartForTest(anchor);
        var slot = coord.CurrentSlot;
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(expanded, monitors.Primary.Id);
        cursor.CursorPos = release;

        Task expansion = timerTicked ? coord.TriggerDragTickAsync() : Task.CompletedTask;
        if (timerTicked)
            await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cursor.CursorPos = new PhysicalPoint(50, 480);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.End, releasePoint: release);

        Assert.Equal(0, translator.TranslateBlockCount);
        Assert.Same(slot, coord.CurrentSlot);
        await ocr.RecognitionStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        OcrLine[] lines = expansionFailed ? [anchorLine] : upward ? [newLine, anchorLine] : [anchorLine, newLine];
        string expectedText = string.Join("\n", lines.Select(line => line.Text));
        translator.TranslateBlockTcs.SetResult(FakeTranslationRouter.CreateResult(expectedText, "zh-CN") with { FromCache = true });
        if (expansionFailed)
            ocr.RecognizeTcs.SetException(OcrException.ModelLoadFailed());
        else
            ocr.RecognizeTcs.SetResult(new OcrLayoutResult(expanded, lines, timings, DateTimeOffset.UtcNow));
        await expansion.WaitAsync(TimeSpan.FromSeconds(2));
        await translator.BlockTranslationStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        for (int i = 0; i < 100 && popup.ShowCount == 0; i++) await Task.Delay(10);

        Assert.Equal(1, capture.CaptureAroundCount);
        Assert.Equal(1, translator.TranslateBlockCount);
        Assert.Equal(expectedText, Assert.Single(popup.ShowCalls).Block.BlockText);
        Assert.Equal(UnionOf(lines), overlay.ShowCalls.Last().Box);
    }

    private static OcrLine MakeLine(int x, int y, int w, int h, string text)
    {
        return new OcrLine(new PhysicalRect(x, y, w, h), Array.Empty<OcrWord>(), text);
    }

    private static IReadOnlyList<OcrLine> Create5Lines()
    {
        // y 100,120,140,160,180 h20
        return new List<OcrLine>
        {
            MakeLine(10, 100, 200, 20, "line0"),
            MakeLine(10, 120, 200, 20, "line1"),
            MakeLine(10, 140, 200, 20, "line2"),
            MakeLine(10, 160, 200, 20, "line3"),
            MakeLine(10, 180, 200, 20, "line4"),
        };
    }

    private static PhysicalRect UnionOf(IEnumerable<OcrLine> lines)
    {
        int minX = lines.Min(l => l.Box.X);
        int minY = lines.Min(l => l.Box.Y);
        int maxR = lines.Max(l => l.Box.Right);
        int maxB = lines.Max(l => l.Box.Bottom);
        return new PhysicalRect(minX, minY, maxR - minX, maxB - minY);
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
        out FakeHotkeyBroker broker)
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

        var settings = Options.Create(new AppSettings { TargetLanguage = "zh-CN" });
        var logger = NullLogger<BlockInteractionCoordinator>.Instance;
        var retry = new QuickTranslate.Infrastructure.Coordination.BlockRetryCoordinator(
            capture, ocr, selector, monitors, settings);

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
    public void Hold_DragDown_ExpandsUnionBox()
    {
        var lines = Create5Lines();
        // 16ms poll cursor Y to expand UnionBox among already OCRed lines
        // anchor 110 (line0), drag to 165 covers lines 0-3
        var expanded = BlockInteractionCoordinator.ExpandSelectedLines(lines, anchorY: 110, dragY: 165);
        var expected = UnionOf(lines.Take(4));
        Assert.Equal(expected, expanded);
    }

    [Fact]
    public void Hold_DragSmall_NoExpand()
    {
        var lines = Create5Lines();
        var initial = lines[0].Box;
        // drag inside anchor line (110 -> 109 still inside 100-120) stays single; snap h/2=10 should not include next line yet
        var expanded = BlockInteractionCoordinator.ExpandSelectedLines(lines, anchorY: 110, dragY: 109);
        Assert.Equal(initial, expanded);
    }

    [Fact]
    public void Drag_OnlyDownward_UpwardIgnored()
    {
        var lines = Create5Lines();
        var initial = lines[0].Box;
        // drag Y < anchor => no change (only downward allowed)
        var expanded = BlockInteractionCoordinator.ExpandSelectedLines(lines, anchorY: 110, dragY: 90);
        Assert.Equal(initial, expanded);

        // Also verify coordinator does not update overlay when dragging upward
        var coord = CreateCoordinator(out var cursor, out var monitors, out var capture, out var ocr, out var selector, out var overlay, out var popup, out var translator, out var escHook, out var broker);
        var ocrResult = new OcrLayoutResult(new PhysicalRect(0, 0, 1200, 720), lines, new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero), DateTimeOffset.Now, 96, 96, "Fake");
        // inject drag state: anchor line0, initial union = line0
        coord.SetDragStateForTest(ocrResult, new PhysicalPoint(50, 110), lines[0].Box, new MonitorId(new IntPtr(1), @"\\.\DISPLAY1"), 96, 96);
        coord.HandleHoldStartForTest(new PhysicalPoint(50, 110));
        cursor.CursorPos = new PhysicalPoint(50, 90); // upward
        int showBefore = overlay.ShowTotalCount;
        int updateBefore = overlay.UpdateCount;
        coord.TriggerDragTickForTest();
        // should not have expanded
        Assert.Equal(showBefore, overlay.ShowTotalCount);
        Assert.Equal(updateBefore, overlay.UpdateCount);
        // drag downward should expand via Update (preview mode), not Show
        cursor.CursorPos = new PhysicalPoint(50, 165);
        coord.TriggerDragTickForTest();
        Assert.True(overlay.UpdateCount > updateBefore);
        var lastBox = overlay.UpdateCalls.Last().Box;
        var expected = UnionOf(lines.Take(4));
        Assert.Equal(expected, lastBox);
    }
    [Fact]
    public void Hold_DragUp_ExpandsUnionBox()
    {
        var lines = Create5Lines();
        // anchor at line 2 (y=150, box 140..160), drag up to 110 covers lines 0, 1, 2
        var expanded = BlockInteractionCoordinator.ExpandSelectedLines(lines, anchorY: 150, dragY: 110);
        var expected = UnionOf(lines.Take(3));
        Assert.Equal(expected, expanded);
    }
    [Fact]
    public void ExpandSelectedLines_MultipleLinesAtSameY_PicksHorizontallyClosestAnchor()
    {
        // 场景：左侧边栏 (x=50, y=100..130) 与右侧正文 (x=600, y=100..130) 在同一 Y 坐标
        // 光标在正文左边缘外 x=590 (不在正文框内，但与正文水平距离 10px vs 与侧栏 350px)
        // 必须按水平最近距离锁定右侧正文行作为锚点，绝不盲目取第一个左栏行
        var sidebarLine = MakeLine(50, 100, 200, 30, "Sidebar line");
        var articleLine0 = MakeLine(600, 100, 400, 30, "Article line 0");
        var articleLine1 = MakeLine(600, 145, 400, 30, "Article line 1");
        var lines = new List<OcrLine> { sidebarLine, articleLine0, articleLine1 };

        // 锚点 (590, 115)，向下拖拽到 150
        var expanded = BlockInteractionCoordinator.ExpandSelectedLines(lines, new PhysicalPoint(590, 115), 150);

        Assert.Equal(UnionOf(new[] { articleLine0, articleLine1 }), expanded);
        Assert.True(expanded.Left >= 600, "Should stay within the article column, not jump to sidebar");
    }
    [Fact]
    public void HandleHoldStart_RealHotkeyHold_AlwaysResetsOcr_CenteredOnCursor()
    {
        var coord = CreateCoordinator(out var cursor, out _, out _, out _, out _, out var overlay, out _, out _, out _, out var broker);
        var oldLines = new List<OcrLine> { MakeLine(100, 100, 300, 30, "Old distant line") };
        var oldOcr = new OcrLayoutResult(new PhysicalRect(0, 0, 1920, 1080), oldLines, new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero), DateTimeOffset.Now);

        // 模拟先前操作留下的旧 OCR 缓存（区域 1920x1080，包含 100,100）
        coord.SetDragStateForTest(oldOcr, new PhysicalPoint(100, 100), oldLines[0].Box, new MonitorId(new IntPtr(1), @"\\.\DISPLAY1"), 96, 96);

        // 用户在远处 (900, 600) 发起新的长按
        cursor.CursorPos = new PhysicalPoint(900, 600);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        // 绝不复用旧 OCR：初框必须紧贴当前新鼠标锚点 (900, 600)，而不是跳到旧位置 (100, 100)
        var lastCall = overlay.ShowCalls.Last();
        Assert.True(lastCall.Box.X >= 870 && lastCall.Box.Right <= 930, $"Overlay must be centered on anchor, got {lastCall.Box}");
        Assert.True(lastCall.Box.Y >= 580 && lastCall.Box.Bottom <= 620, $"Overlay must be centered on anchor, got {lastCall.Box}");
    }

    [Fact]
    public void HandleHoldEnd_ShowsTranslatingStatusIndicator_AtFinalUnion()
    {
        var coord = CreateCoordinator(out var cursor, out _, out _, out _, out _, out var overlay, out var popup, out var translator, out _, out var broker);
        var lines = Create5Lines();
        var ocrResult = new OcrLayoutResult(new PhysicalRect(0, 0, 1200, 720), lines, new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero), DateTimeOffset.Now);

        coord.SetDragStateForTest(ocrResult, new PhysicalPoint(50, 110), lines[0].Box, new MonitorId(new IntPtr(1), @"\\.\DISPLAY1"), 96, 96);
        coord.HandleHoldStartForTest(new PhysicalPoint(50, 110));

        // 模拟松开
        coord.HandleHoldEndForTest();

        // 验证松开后立即向用户呈现“正在翻译…”状态反馈，防止框卡住不知在干什么
        var field = typeof(BlockInteractionCoordinator).GetField("_statusIndicator", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var indicator = field?.GetValue(coord) as FakeStatusIndicatorService;
        Assert.NotNull(indicator);
        Assert.Contains(indicator!.ShowMessages, m => m.Contains("正在翻译"));
    }

    [Fact]
    public void HandleHoldStart_ShowsRecognizingStatusIndicator_AtInitialUnion()
    {
        var coord = CreateCoordinator(out var cursor, out _, out _, out _, out _, out var overlay, out _, out _, out _, out var broker);
        cursor.CursorPos = new PhysicalPoint(50, 110);
        broker.RaiseBlockHoldStateChanged(HotkeyHoldPhase.Start);

        var field = typeof(BlockInteractionCoordinator).GetField("_statusIndicator", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var indicator = field?.GetValue(coord) as FakeStatusIndicatorService;
        Assert.NotNull(indicator);
        Assert.Contains(indicator!.ShowMessages, m => m.Contains("正在识别"));
    }

    [Fact]
    public void ExpandSelectedLines_DistantAnchor_ReturnsEmpty_PreventsFarJumping()
    {
        var lines = Create5Lines(); // y: 100..200
        // 光标在远处 y=800 (远离所有行 600px)
        var expanded = BlockInteractionCoordinator.ExpandSelectedLines(lines, new PhysicalPoint(50, 800), 820);
        // 绝不跨屏吸附到顶部的行，应返回空矩形由上层保持平滑自由拉伸
        Assert.True(expanded.IsEmpty, $"Distant anchor should return empty, got {expanded}");
    }

    [Fact]
    public async Task TranslateAndDisplayBlockAsync_OnException_HidesStatusAndOverlay_ShowsError()
    {
        var coord = CreateCoordinator(out var cursor, out _, out _, out _, out _, out var overlay, out var popup, out var translator, out _, out _);
        translator.TranslateBlockTcs.SetException(new QuickTranslate.Core.Translation.TranslationException(
            QuickTranslate.Core.Translation.TranslationErrorCode.Timeout, "API timeout"));

        var lines = Create5Lines();
        var block = new BlockSelectionResult("sample text", lines[0].Box, lines, SelectionKind.Block, Guid.NewGuid(), false);
        var slot = new BlockInteractionCoordinator.OperationSlot(Guid.NewGuid(), new CancellationTokenSource(), AppState.Translating);

        var currentField = typeof(BlockInteractionCoordinator).GetField("_current", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        currentField?.SetValue(coord, slot);

        var method = typeof(BlockInteractionCoordinator).GetMethod(
            "TranslateAndDisplayBlockAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.NotNull(method);

        var task = (Task)method!.Invoke(coord, new object[] { slot, block, new MonitorId(new IntPtr(1), @"\\.\DISPLAY1"), (uint)96, (uint)96, (long)0, false, false })!;
        await task;

        var field = typeof(BlockInteractionCoordinator).GetField("_statusIndicator", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        var indicator = field?.GetValue(coord) as FakeStatusIndicatorService;
        Assert.NotNull(indicator);
        Assert.True(indicator!.HideCount > 0, "StatusIndicator must be hidden on error");
        Assert.True(overlay.HideAllCount > 0, "Overlay must be hidden on error");
        Assert.NotEmpty(popup.ShowErrorCalls);
    }
}
