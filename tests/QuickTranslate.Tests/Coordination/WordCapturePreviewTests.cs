using System.Reflection;
using QuickTranslate.App.Coordination;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;
using Xunit;

namespace QuickTranslate.Tests.Coordination;

/// <summary>
/// Word 模式新交互：选取前虚线范围框、截图尺寸 15 词×4 行、选定框超时自动消失。
/// </summary>
public class WordCapturePreviewTests
{
    private static readonly MonitorId Mid = new(new IntPtr(1), @"\\.\DISPLAY1");

    private static OcrLayoutResult CreateOcrResult(PhysicalRect region, params OcrLine[] lines)
    {
        return new OcrLayoutResult(
            CaptureRegion: region,
            Lines: lines,
            Timings: new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
            CaptureTime: DateTimeOffset.Now,
            DpiX: 96,
            DpiY: 96,
            EngineName: "FakeOcr");
    }

    private static OcrLine MakeLine(int x, int y, int w, int h)
    {
        var words = new[] { new OcrWord(new PhysicalRect(x, y, w, h), "hello", 0.9f, 0) };
        return new OcrLine(new PhysicalRect(x, y, w, h), words, "hello");
    }

    private static void SetAutoHideMs(int ms)
    {
        var field = typeof(SelectionOptions).GetField("SelectionAutoHideMs",
            BindingFlags.Static | BindingFlags.Public);
        Assert.NotNull(field);
        field!.SetValue(null, ms);
    }

    [Fact]
    public async Task WordInputReturnsWhileWarmOcrIsExecuting()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _, out var capture, out var ocr, out _,
            out var overlay, out var translator, out _);
        var region = new PhysicalRect(300, 300, 400, 200);
        var enteredRecognition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRecognition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        capture.CaptureAroundFunc = (_, _) => FakeScreenCapture.CreateFrame(region, Mid);
        ocr.BeforeRecognition = () =>
        {
            enteredRecognition.TrySetResult();
            allowRecognition.Task.GetAwaiter().GetResult();
        };

        var input = Task.Run(() => broker.RaiseHotkeyFired(HotkeyEventType.Word));
        try
        {
            await enteredRecognition.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await input.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, overlay.PreviewShowCount);
            broker.RaiseHotkeyFired(HotkeyEventType.Escape);
            Assert.True(ocr.LastRecognitionToken.IsCancellationRequested);
            Assert.Equal(AppState.Idle, coord.State);
            Assert.Equal(0, translator.TranslateWordCount);
        }
        finally
        {
            coord.CancelAll(returnIdle: true);
            allowRecognition.TrySetResult();
            ocr.RecognizeTcs.TrySetResult(CreateOcrResult(region));
            await input.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task PreviewRangeBox_ShownBeforeOcr_SolidSelectionAfter()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out _,
            out var overlay, out var translator, out var popup);

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);

        capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(400, 300, 720, 320), Mid));
        await Task.Delay(40);

        // OCR 尚未完成：范围预览框（虚线）已出现，选定框尚未出现
        Assert.Equal(1, overlay.PreviewShowCount);
        Assert.Equal(0, overlay.SelectionShowCount);
        Assert.Equal(new PhysicalRect(400, 300, 720, 320), overlay.ShowCalls[^1].Box);
        Assert.True(overlay.ShowCalls[^1].Preview);

        ocr.RecognizeTcs.SetResult(CreateOcrResult(new PhysicalRect(400, 300, 720, 320)));
        await Task.Delay(40);

        // 选词完成：实线选定框出现
        Assert.Equal(1, overlay.SelectionShowCount);
        Assert.False(overlay.ShowCalls[^1].Preview);

        translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
        await Task.Delay(400);

        Assert.Equal(AppState.Displaying, coord.State);
        Assert.Equal(1, popup.ShowCount);
    }

    [Fact]
    public async Task Recognize_PassesFocusBand_CenteredOnCursor()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out var cursor, out _,
            out var capture, out var ocr, out _,
            out _, out _, out _);

        cursor.CursorPos = new PhysicalPoint(500, 400);
        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);

        capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(300, 300, 400, 200), Mid));
        await Task.Delay(30);

        ocr.RecognizeTcs.SetResult(CreateOcrResult(new PhysicalRect(300, 300, 400, 200)));
        await Task.Delay(40);

        // Word 模式每次识别（含触边重抓）都必须携带焦点带：光标 ±1.5 估值行高
        // （20px → ±30px），带外行不跑 rec（扩抓后行多时避免无效识别）。
        Assert.NotEmpty(ocr.FocusBands);
        Assert.Equal(0, cursor.MonitorLookupCount);
        Assert.All(ocr.FocusBands, band =>
        {
            Assert.NotNull(band);
            Assert.Equal(400 - 30, band!.Value.Top);
            Assert.Equal(400 + 30, band.Value.Bottom);
        });
    }

    [Fact]
    public async Task InitialCaptureSize_Is15WordsBy4Lines()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out _,
            out var overlay, out var translator, out var popup);

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);

        capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 720, 320), Mid));
        await Task.Delay(30);

        // 估值行高 20：宽 = 15 × 0.62 × 20 × 首捕系数 2.0 = 372，高 = 4 × 20 = 80
        // （首捕宽度加倍：估行高对大字号偏小，186px 几乎必然横向截断触发二次 OCR）
        Assert.NotEmpty(capture.CaptureAroundSizes);
        Assert.Equal(372, capture.CaptureAroundSizes[0].Width);
        Assert.Equal(80, capture.CaptureAroundSizes[0].Height);

        ocr.RecognizeTcs.SetResult(CreateOcrResult(new PhysicalRect(0, 0, 720, 320)));
        translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
        await Task.Delay(400);
    }

    [Fact]
    public async Task EdgeClippedSelection_RetriesWithActualLineHeight()
    {
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out var selector,
            out var overlay, out var translator, out var popup);

        int selectCall = 0;
        selector.SelectFunc = (_, _, _) =>
        {
            selectCall++;
            // 第一次：词框贴近截图左边缘（被截断风险）→ 触发重抓
            // 第二次：返回居中词框 → 不再重抓
            var box = selectCall == 1
                ? new PhysicalRect(43, 20, 50, 20)
                : new PhysicalRect(100, 100, 50, 20);
            return new SelectionResult(
                Text: "hello",
                ContextLine: "hello world",
                Box: box,
                Kind: SelectionKind.Word,
                Confidence: 0.95f,
                OperationId: Guid.NewGuid(),
                NoTextFound: false);
        };

        // OCR 结果含光标所在行（行高 30），供重抓尺寸计算。
        // 行框必须在截图区域内（真实 OCR 输出总是如此），且四面距边缘 ≥10px
        // 以免触发“光标附近行触边”的额外重抓信号
        var frame = new PhysicalRect(40, 0, 186, 80);
        var ocrResult = CreateOcrResult(frame, MakeLine(60, 40, 150, 30));

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);
        capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(frame, Mid));
        await Task.Delay(30);
        ocr.RecognizeTcs.SetResult(ocrResult);
        await Task.Delay(60);

        // 第二次截图：横向触边 → 宽翻倍 max(186×2, 15×0.62×30=279) = 372；
        // 纵向未触边但行高重算更大 → 高 = max(80, 4×30=120) = 120（只增不减）
        Assert.Equal(2, capture.CaptureAroundCount);
        Assert.Equal(372, capture.CaptureAroundSizes[1].Width);
        Assert.Equal(120, capture.CaptureAroundSizes[1].Height);

        translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
        await Task.Delay(400);

        Assert.Equal(AppState.Displaying, coord.State);
        Assert.Equal(1, overlay.SelectionShowCount);
    }

    [Fact]
    public async Task SelectionBox_AutoHides_AfterTimeout()
    {
        // 计时从 Popup 出现开始；400ms 足够在读取基线后触发
        SetAutoHideMs(400);
        try
        {
            var coord = CoordinatorTestHelpers.CreateCoordinator(
                out _, out var broker, out _, out _,
                out var capture, out var ocr, out _,
                out var overlay, out var translator, out var popup);

            broker.RaiseHotkeyFired(HotkeyEventType.Word);
            await Task.Delay(30);
            capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
                new PhysicalRect(0, 0, 720, 320), Mid));
            await Task.Delay(30);
            ocr.RecognizeTcs.SetResult(CreateOcrResult(new PhysicalRect(0, 0, 720, 320)));
            await Task.Delay(40);
            translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
            await Task.Delay(350);

            Assert.Equal(AppState.Displaying, coord.State);
            int hidesBefore = overlay.HideAllCount;

            // 超时后选定框自动收起（Popup 保留）
            await Task.Delay(450);
            Assert.True(overlay.HideAllCount > hidesBefore);
            Assert.Equal(1, popup.ShowCount);
        }
        finally
        {
            SetAutoHideMs(5000);
        }
    }

    [Fact]
    public async Task CancelAll_BeforeTimeout_PreventsAutoHideDoubleFire()
    {
        SetAutoHideMs(400);
        try
        {
            var coord = CoordinatorTestHelpers.CreateCoordinator(
                out _, out var broker, out _, out _,
                out var capture, out var ocr, out _,
                out var overlay, out var translator, out var popup);

            broker.RaiseHotkeyFired(HotkeyEventType.Word);
            await Task.Delay(30);
            capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
                new PhysicalRect(0, 0, 720, 320), Mid));
            await Task.Delay(30);
            ocr.RecognizeTcs.SetResult(CreateOcrResult(new PhysicalRect(0, 0, 720, 320)));
            await Task.Delay(40);
            translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
            await Task.Delay(350);

            // Esc 取消：自动隐藏计时器一并取消，之后不应再有额外汇隐藏
            coord.CancelAll(returnIdle: true);
            int hidesAfterCancel = overlay.HideAllCount;
            await Task.Delay(450);

            Assert.Equal(hidesAfterCancel, overlay.HideAllCount);
            Assert.Equal(AppState.Idle, coord.State);
        }
        finally
        {
            SetAutoHideMs(5000);
        }
    }

    [Fact]
    public async Task OffCursorSelection_WithEdgeClippedLine_Retries()
    {
        // 选框明显偏离光标（段落首尾常见：光标下的词贴截图边缘被截断/漏检，
        // 选择器退而选了邻近词）且光标附近行触碰截图边缘 → 应扩大宽度重抓
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out var selector,
            out var overlay, out var translator, out var popup);

        int selectCall = 0;
        selector.SelectFunc = (_, _, _) =>
        {
            selectCall++;
            // 第一次：选框在光标右侧远处（光标 100,100），且自身未触边；
            // 第二次：返回包含光标的词框 → 不再重抓
            var box = selectCall == 1
                ? new PhysicalRect(150, 50, 20, 20)
                : new PhysicalRect(90, 95, 30, 20);
            return new SelectionResult(
                Text: "hello",
                ContextLine: "hello world",
                Box: box,
                Kind: SelectionKind.Word,
                Confidence: 0.95f,
                OperationId: Guid.NewGuid(),
                NoTextFound: false);
        };

        // 光标所在行触碰截图左边缘（行高 30）
        var frame = new PhysicalRect(0, 0, 186, 160);
        var ocrResult = CreateOcrResult(frame, MakeLine(0, 90, 186, 30));

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);
        capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(frame, Mid));
        await Task.Delay(30);
        ocr.RecognizeTcs.SetResult(ocrResult);
        await Task.Delay(60);

        // 横向触边（光标附近行贴左缘）→ 宽翻倍 max(186×2, 15×0.62×30=279) = 372；
        // 纵向无触边信号 → 高保持 max(160, 4×30=120) = 160
        Assert.Equal(2, capture.CaptureAroundCount);
        Assert.Equal(372, capture.CaptureAroundSizes[1].Width);
        Assert.Equal(160, capture.CaptureAroundSizes[1].Height);

        translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
        await Task.Delay(400);

        Assert.Equal(AppState.Displaying, coord.State);
        Assert.Equal(1, overlay.SelectionShowCount);
    }

    [Fact]
    public async Task EmptyRetry_KeepsFirstWordAndClampsToItsCaptureRegion()
    {
        var coordinator = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out var selector,
            out var overlay, out var translator, out var popup);
        var first = new PhysicalRect(30, 50, 186, 100);
        var larger = new PhysicalRect(0, 50, 372, 100);
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(first, Mid));
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(larger, Mid));
        ocr.QueuedResults.Enqueue(CreateOcrResult(first));
        ocr.QueuedResults.Enqueue(CreateOcrResult(larger));
        selector.SelectFunc = (layout, _, _) => layout.CaptureRegion == first
            ? new SelectionResult("first", "first word", new PhysicalRect(25, 90, 35, 20),
                SelectionKind.Word, 0.95f, Guid.NewGuid())
            : new SelectionResult(null, null, default, SelectionKind.Word, null, Guid.NewGuid(), NoTextFound: true);
        translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("first", "zh-CN") with { FromCache = true });

        try
        {
            broker.RaiseHotkeyFired(HotkeyEventType.Word);
            await popup.Displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, ocr.RecognizeCount);
            Assert.Equal(0, popup.ShowErrorCount);
            var selection = Assert.Single(overlay.ShowCalls.Where(call => !call.Preview));
            Assert.Equal(new PhysicalRect(30, 90, 30, 20), selection.Box);
            Assert.Equal("first", Assert.Single(popup.ShowCalls).Sel.Text);
        }
        finally
        {
            coordinator.CancelAll(returnIdle: true);
        }
    }

    [Fact]
    public async Task WordAtMonitorEdge_DoesNotRetryBeyondTheDisplay()
    {
        var coordinator = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out var cursor, out _,
            out var capture, out var ocr, out var selector,
            out var overlay, out var translator, out var popup);
        cursor.CursorPos = new PhysicalPoint(8, 100);
        var region = new PhysicalRect(0, 60, 372, 80);
        var word = new PhysicalRect(2, 90, 40, 20);
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(region, Mid));
        ocr.QueuedResults.Enqueue(CreateOcrResult(region));
        selector.SelectFunc = (_, _, _) =>
            new SelectionResult("edge", "edge word", word, SelectionKind.Word, 0.95f, Guid.NewGuid());
        translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("edge", "zh-CN") with { FromCache = true });

        try
        {
            broker.RaiseHotkeyFired(HotkeyEventType.Word);
            await popup.Displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(1, capture.CaptureAroundCount);
            Assert.Equal(word, Assert.Single(overlay.ShowCalls.Where(call => !call.Preview)).Box);
        }
        finally
        {
            coordinator.CancelAll(returnIdle: true);
        }
    }

    [Theory]
    [InlineData(121)] // 完全分离的相邻框
    [InlineData(117)] // OCR 框重合 1 像素，仍然是相邻词
    public async Task RetryFindingAnAdjacentWord_KeepsWordUnderCursor(int neighborX)
    {
        var coordinator = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out var selector,
            out var overlay, out var translator, out var popup);
        var first = new PhysicalRect(90, 50, 186, 100);
        var larger = new PhysicalRect(0, 50, 372, 100);
        var hit = new PhysicalRect(94, 90, 24, 20);
        var neighbor = new PhysicalRect(neighborX, 90, 27, 20);
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(first, Mid));
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(larger, Mid));
        ocr.QueuedResults.Enqueue(CreateOcrResult(first));
        ocr.QueuedResults.Enqueue(CreateOcrResult(larger));
        selector.SelectFunc = (layout, _, _) => layout.CaptureRegion == first
            ? new SelectionResult("target", "target neighbor", hit, SelectionKind.Word, 0.95f, Guid.NewGuid())
            : new SelectionResult("neighbor", "target neighbor", neighbor, SelectionKind.Word, 0.96f, Guid.NewGuid());
        translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("target", "zh-CN") with { FromCache = true });

        try
        {
            broker.RaiseHotkeyFired(HotkeyEventType.Word);
            await popup.Displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, ocr.RecognizeCount);
            Assert.Equal(hit, Assert.Single(overlay.ShowCalls.Where(call => !call.Preview)).Box);
            Assert.Equal("target", Assert.Single(popup.ShowCalls).Sel.Text);
        }
        finally
        {
            coordinator.CancelAll(returnIdle: true);
        }
    }

    [Theory]
    [InlineData(184, 320, 42, "neighbor", false)] // 首框离光标 2 px，新框离光标 20 px
    [InlineData(214, 185, 91, "neighboringword", false)] // 新框覆盖首框中心，但丢掉光标命中
    [InlineData(180, 304, 42, "neighbor", true)] // 两个词框都略偏离光标，新框更近
    [InlineData(184, 80, 231, "Transcontinentalisation", true)] // 补全左侧截断，且覆盖光标
    [InlineData(214, 80, 219, "Transcontinentalisation", true)] // 补全左侧截断，词框末端略偏移
    public async Task EdgeClippedWord_RetryPrefersCloserBoxOrRecoversTheSameWord(
        int firstWidth, int retryX, int retryWidth, string retryText, bool useRetry)
    {
        var coordinator = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out var cursor, out _,
            out var capture, out var ocr, out var selector,
            out var overlay, out var translator, out var popup);
        selector.SelectFunc = new WordSelector(new DefaultWordBoxResolver()).SelectWord;
        cursor.CursorPos = new PhysicalPoint(300, 200);

        const string firstText = "continentalisation";
        var firstCapture = new PhysicalRect(114, 160, 372, 80);
        var retryCapture = new PhysicalRect(0, 160, 744, 80);
        var firstBox = new PhysicalRect(115, 192, firstWidth, 16);
        var retryBox = new PhysicalRect(retryX, 192, retryWidth, 16);
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(firstCapture, Mid));
        capture.QueuedFrames.Enqueue(FakeScreenCapture.CreateFrame(retryCapture, Mid));
        ocr.QueuedResults.Enqueue(CreateOcrResult(firstCapture, new OcrLine(firstBox,
            [new OcrWord(firstBox, firstText, 0.98f, 0)], firstText)));
        ocr.QueuedResults.Enqueue(CreateOcrResult(retryCapture, new OcrLine(retryBox,
            [new OcrWord(retryBox, retryText, 0.98f, 0)], retryText)));

        var expectedText = useRetry ? retryText : firstText;
        var expectedBox = useRetry ? retryBox : firstBox;
        translator.TranslateWordTcs.SetResult(
            FakeTranslationRouter.CreateResult(expectedText, "zh-CN") with { FromCache = true });

        try
        {
            broker.RaiseHotkeyFired(HotkeyEventType.Word);
            await popup.Displayed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal(2, ocr.RecognizeCount);
            Assert.Equal(expectedBox, Assert.Single(overlay.ShowCalls.Where(call => !call.Preview)).Box);
            Assert.Equal(expectedText, Assert.Single(popup.ShowCalls).Sel.Text);
        }
        finally
        {
            coordinator.CancelAll(returnIdle: true);
        }
    }

    [Fact]
    public async Task NoTextFound_RetriesWithDoubledSize()
    {
        // 首次未识别到文字 → 范围可能太小，双向翻倍重抓一次
        var coord = CoordinatorTestHelpers.CreateCoordinator(
            out _, out var broker, out _, out _,
            out var capture, out var ocr, out var selector,
            out var overlay, out var translator, out var popup);

        selector.SelectFunc = (_, _, _) => new SelectionResult(
            Text: null,
            ContextLine: null,
            Box: default,
            Kind: SelectionKind.Word,
            Confidence: null,
            OperationId: Guid.NewGuid(),
            NoTextFound: true);

        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(30);
        capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
            new PhysicalRect(0, 0, 186, 80), Mid));
        await Task.Delay(30);
        ocr.RecognizeTcs.SetResult(CreateOcrResult(new PhysicalRect(0, 0, 186, 80)));
        await Task.Delay(80);

        Assert.Equal(2, capture.CaptureAroundCount);
        Assert.Equal(372, capture.CaptureAroundSizes[1].Width);
        Assert.Equal(160, capture.CaptureAroundSizes[1].Height);

        // 重抓后仍未识别到 → 错误提示，不画选框
        Assert.Equal(0, overlay.SelectionShowCount);
        Assert.Equal(1, popup.ShowErrorCount);
    }
}
