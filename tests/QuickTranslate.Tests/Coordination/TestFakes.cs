using System.Drawing;
using System.Drawing.Imaging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Coordination;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Common;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.Tests.Coordination;

public class FakeHotkeyBroker : IHotkeyBroker
{
    public event EventHandler<HotkeyEvent>? HotkeyFired;
    public event EventHandler<HotkeyHoldEventArgs>? BlockHoldStateChanged;

    public List<AppSettings> RegisterDefaultsCalls { get; } = new();
    public List<(HotkeyCombo Word, HotkeyCombo Block)> UpdateCalls { get; } = new();
    public int UnregisterAllCount { get; private set; }
    public Func<HotkeyModifiers, KeyboardKey, bool>? ProbeFunc { get; set; }
    public HotkeyRegistration Registration { get; private set; } = new(null, null);

    public void RegisterDefaultsFromSettings(AppSettings settings)
    {
        RegisterDefaultsCalls.Add(settings);
        Registration = new(new(settings.WordHotkey.Modifiers, settings.WordHotkey.Key),
            new(settings.BlockHotkey.Modifiers, settings.BlockHotkey.Key));
    }

    public Result TryUpdateHotkeys(HotkeyCombo newWord, HotkeyCombo newBlock)
    {
        UpdateCalls.Add((newWord, newBlock));
        Registration = new(new(newWord.Modifiers, newWord.Key), new(newBlock.Modifiers, newBlock.Key));
        return Result.Ok();
    }

    public bool Probe(HotkeyModifiers mods, KeyboardKey key)
    {
        return ProbeFunc != null ? ProbeFunc(mods, key) : true;
    }

    public void UnregisterAll()
    {
        UnregisterAllCount++;
        Registration = new(null, null);
    }

    public void RaiseHotkeyFired(HotkeyEventType type)
        => HotkeyFired?.Invoke(this, new HotkeyEvent(type, DateTimeOffset.Now));

    public void RaiseBlockHoldStateChanged(HotkeyHoldPhase phase, TimeSpan? duration = null, PhysicalPoint? releasePoint = null)
        => BlockHoldStateChanged?.Invoke(this, new HotkeyHoldEventArgs(
            HotkeyEventType.Block, phase, duration ?? TimeSpan.FromMilliseconds(400), DateTimeOffset.Now, 0xB002)
            { ReleasePoint = releasePoint });
}

public class FakeAppLifecycle : IAppLifecycle
{
    public bool IsPaused { get; private set; }
    public event EventHandler? Paused;
    public event EventHandler? Resumed;
    public event EventHandler<int>? ShuttingDown;

    public void Pause() { IsPaused = true; Paused?.Invoke(this, EventArgs.Empty); }
    public void Resume() { IsPaused = false; Resumed?.Invoke(this, EventArgs.Empty); }
    public void Shutdown(int exitCode = 0) => ShuttingDown?.Invoke(this, exitCode);
    public void SetPaused(bool paused) => IsPaused = paused;
}

public class FakeCursorService : ICursorService
{
    public PhysicalPoint CursorPos { get; set; } = new(100, 100);
    public MonitorId OutMonitorId { get; set; } = new(new IntPtr(1), @"\\.\DISPLAY1");
    public int MonitorLookupCount { get; private set; }

    public PhysicalPoint GetPhysicalCursorPos() => CursorPos;

    public PhysicalPoint GetPhysicalCursorPos(out MonitorId monitorId)
    {
        MonitorLookupCount++;
        monitorId = OutMonitorId;
        return CursorPos;
    }
}

public class FakeMonitorService : IMonitorService
{
    public MonitorInfo Primary { get; set; } = new(
        Id: new MonitorId(new IntPtr(1), @"\\.\DISPLAY1"),
        DeviceName: @"\\.\DISPLAY1",
        Bounds: new PhysicalRect(0, 0, 1920, 1080),
        WorkArea: new PhysicalRect(0, 0, 1920, 1040),
        DpiX: 96,
        DpiY: 96,
        IsPrimary: true);

    public Func<IntPtr, MonitorId>? MonitorFromWindowFunc { get; set; }
    public Func<PhysicalPoint, MonitorInfo?>? TryGetMonitorFromPointFunc { get; set; }

    public IReadOnlyList<MonitorInfo> EnumerateMonitors() => new[] { Primary };

    public MonitorInfo? TryGetMonitorFromPoint(PhysicalPoint pt)
        => TryGetMonitorFromPointFunc is { } find ? find(pt) : Primary;

    public MonitorInfo? TryGetPrimary() => Primary;

    public MonitorId MonitorFromWindow(IntPtr hwnd)
    {
        if (MonitorFromWindowFunc != null) return MonitorFromWindowFunc(hwnd);
        return Primary.Id;
    }
}

public class FakeScreenCapture : IScreenCapture
{
    public TaskCompletionSource<ScreenFrame> CaptureAroundTcs { get; set; } = new();
    public int CaptureAroundCount { get; private set; }
    public List<PhysicalSize> CaptureAroundSizes { get; } = new();
    public Queue<ScreenFrame> QueuedFrames { get; } = new();
    public Func<PhysicalPoint, PhysicalSize, ScreenFrame>? CaptureAroundFunc { get; set; }
    public List<ScreenFrame> CapturedRectFrames { get; } = new();
    public Func<PhysicalRect, MonitorId?, ScreenFrame>? CaptureRectFunc { get; set; }

    public Task<ScreenFrame> CaptureAroundAsync(PhysicalPoint anchor, PhysicalSize size, CancellationToken ct = default)
    {
        CaptureAroundCount++;
        CaptureAroundSizes.Add(size);
        if (CaptureAroundFunc != null) return Task.FromResult(CaptureAroundFunc(anchor, size));
        if (QueuedFrames.Count > 0) return Task.FromResult(QueuedFrames.Dequeue());
        return CaptureAroundTcs.Task;
    }

    public Task<ScreenFrame> CaptureRectAsync(PhysicalRect region, MonitorId? monitorHint = null, CancellationToken ct = default)
    {
        var frame = CaptureRectFunc?.Invoke(region, monitorHint) ?? CreateFrame(region, monitorHint ?? MonitorId.Empty);
        CapturedRectFrames.Add(frame);
        return Task.FromResult(frame);
    }

    public static ScreenFrame CreateFrame(PhysicalRect region, MonitorId monitorId)
    {
        var bmp = new Bitmap(Math.Max(1, region.Width), Math.Max(1, region.Height), PixelFormat.Format32bppArgb);
        return new ScreenFrame(bmp, region, monitorId);
    }
}

public class FakeOcrEngine : IOcrEngine
{
    public TaskCompletionSource<OcrLayoutResult> RecognizeTcs { get; set; } = new();
    public TaskCompletionSource RecognitionStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int RecognizeCount { get; private set; }
    public bool IgnoreCancellation { get; set; }
    public CancellationToken LastRecognitionToken { get; private set; }
    public Func<Exception>? InferenceFailureFactory { get; set; }
    public Action? BeforeRecognition { get; set; }
    /// <summary>每次识别调用收到的焦点带（Block 模式：光标 ±120px；Word 模式：光标 ±1.5 行高）。</summary>
    public List<PhysicalRect?> FocusBands { get; } = new();
    /// <summary>同帧多次识别（如触带扩展）时按序返回的预置结果，空则走 RecognizeTcs。</summary>
    public Queue<OcrLayoutResult> QueuedResults { get; } = new();
    public List<bool> ForceCpuCalls { get; } = new();
    public List<string> RecognizeHolderChoices { get; } = new();

    public string EngineName => "FakeOcr";
    public bool IsAvailable => true;
    public event EventHandler? SessionCreated;

    public Task<OcrLayoutResult> RecognizeAsync(ScreenFrame frame, PhysicalRect? focusBand, CancellationToken ct = default, bool forceCpu = false)
    {
        FocusBands.Add(focusBand);
        ForceCpuCalls.Add(forceCpu);
        RecognizeHolderChoices.Add(forceCpu ? "CPU" : "CPU");
        if (QueuedResults.Count > 0)
        {
            RecognizeCount++;
            return Task.FromResult(QueuedResults.Dequeue());
        }
        return RecognizeCoreAsync(frame, ct);
    }

    public async Task<OcrLayoutResult> RecognizeAsync(ScreenFrame frame, CancellationToken ct = default, bool forceCpu = false)
    {
        // direct call without focusBand: track forceCpu as well
        ForceCpuCalls.Add(forceCpu);
        RecognizeHolderChoices.Add(forceCpu ? "CPU" : "CPU");
        if (QueuedResults.Count > 0)
        {
            RecognizeCount++;
            return QueuedResults.Dequeue();
        }
        return await RecognizeCoreAsync(frame, ct).ConfigureAwait(false);
    }

    private async Task<OcrLayoutResult> RecognizeCoreAsync(ScreenFrame frame, CancellationToken ct)
    {
        RecognizeCount++;
        LastRecognitionToken = ct;
        BeforeRecognition?.Invoke();
        RecognitionStarted.TrySetResult();
        var tcs = RecognizeTcs;
        var failureFactory = InferenceFailureFactory;
        try
        {
            if (failureFactory != null)
            {
                await Task.Yield();
                var ex = failureFactory();
                tcs.TrySetException(ex);
            }

            if (!IgnoreCancellation)
            {
                var cancelTask = Task.Delay(Timeout.Infinite, ct);
                var completed = await Task.WhenAny(tcs.Task, cancelTask).ConfigureAwait(false);
                if (completed == cancelTask) ct.ThrowIfCancellationRequested();
            }
            var result = await tcs.Task.ConfigureAwait(false);
            return result;
        }
        catch (OperationCanceledException oce)
        {
            throw OcrException.Cancelled(oce.Message, oce);
        }
        catch (OcrException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw OcrException.InferenceFailed(ex.Message, ex);
        }
    }

    public Task WarmUpAsync(CancellationToken ct = default) => Task.CompletedTask;

    public static OcrLayoutResult CreateResult(PhysicalRect captureRegion)
    {
        return new OcrLayoutResult(
            CaptureRegion: captureRegion,
            Lines: Array.Empty<OcrLine>(),
            Timings: new OcrTimings(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero),
            CaptureTime: DateTimeOffset.Now,
            DpiX: 96,
            DpiY: 96,
            EngineName: "FakeOcr");
    }
}

public class FakeWordSelector : IWordSelector
{
    public Func<OcrLayoutResult, PhysicalPoint, SelectionOptions?, SelectionResult>? SelectFunc { get; set; }

    public SelectionResult SelectWord(OcrLayoutResult ocr, PhysicalPoint anchor, SelectionOptions? opts = null)
    {
        if (SelectFunc != null) return SelectFunc(ocr, anchor, opts);
        return new SelectionResult(
            Text: "hello",
            ContextLine: "hello world",
            Box: new PhysicalRect(100, 100, 50, 20),
            Kind: SelectionKind.Word,
            Confidence: 0.95f,
            OperationId: Guid.NewGuid(),
            NoTextFound: false);
    }
}

public class FakeOverlayService : ISelectionOverlayService
{
    public Dictionary<MonitorId, int> ShowCountByMonitor { get; } = new();
    public int ShowTotalCount { get; private set; }
    public int PreviewShowCount { get; private set; }
    public int SelectionShowCount { get; private set; }
    public int UpdateCount { get; private set; }
    public int HideCount { get; private set; }
    public int HideAllCount { get; private set; }
    public List<(PhysicalRect Box, MonitorId Monitor, uint DpiX, uint DpiY, bool Preview)> ShowCalls { get; } = new();
    public List<(PhysicalRect Box, MonitorId Monitor, uint DpiX, uint DpiY)> UpdateCalls { get; } = new();

    public void Show(PhysicalRect physicalBox, MonitorId monitorId, uint dpiX = 96, uint dpiY = 96, bool preview = false)
    {
        if (preview) PreviewShowCount++;
        else SelectionShowCount++;
        ShowTotalCount++;
        ShowCountByMonitor.TryGetValue(monitorId, out var c);
        ShowCountByMonitor[monitorId] = c + 1;
        ShowCalls.Add((physicalBox, monitorId, dpiX, dpiY, preview));
    }

    public void Update(PhysicalRect physicalBox, MonitorId monitorId, uint dpiX = 96, uint dpiY = 96)
    {
        UpdateCount++;
        UpdateCalls.Add((physicalBox, monitorId, dpiX, dpiY));
    }

    public void Hide(MonitorId monitorId) => HideCount++;

    public void HideAll() => HideAllCount++;

    public IReadOnlyDictionary<MonitorId, (IntPtr hwnd, DipRect lastDipRect)> Inspect()
        => new Dictionary<MonitorId, (IntPtr, DipRect)>();
}

public class FakeTranslationRouter : ITranslationRouter
{
    public TaskCompletionSource<TranslationResult> TranslateWordTcs { get; set; } = new();
    public TaskCompletionSource<TranslationResult> TranslateBlockTcs { get; set; } = new();
    public TaskCompletionSource BlockTranslationStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int TranslateWordCount { get; private set; }
    public int TranslateBlockCount { get; private set; }

    public Task<TranslationResult> TranslateWordAsync(string word, string targetLang, CancellationToken ct = default)
    {
        TranslateWordCount++;
        return TranslateWordTcs.Task;
    }

    public Task<TranslationResult> TranslateBlockAsync(string blockText, string targetLang, CancellationToken ct = default)
    {
        TranslateBlockCount++;
        BlockTranslationStarted.TrySetResult();
        return TranslateBlockTcs.Task;
    }

    public static TranslationResult CreateResult(string source, string targetLang)
    {
        return new TranslationResult(
            NormalizedKey: source.ToLowerInvariant(),
            SourceText: source,
            TargetText: "translated-" + source,
            TargetLanguage: targetLang,
            FromCache: false,
            FromDictionary: false,
            NeedsOnline: false);
    }
}

public class FakePopupService : IWordPopupService
{
    public TaskCompletionSource Displayed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int ShowCount { get; private set; }
    public int HideCount { get; private set; }
    public int HideAllCount { get; private set; }
    public int ShowErrorCount { get; private set; }
    public List<(SelectionResult Sel, TranslationResult Trans, MonitorId Monitor, PhysicalRect Box)> ShowCalls { get; } = new();
    public List<(MonitorId Monitor, PhysicalRect Box, uint DpiX, uint DpiY, string Msg, Guid OpId)> ShowErrorCalls { get; } = new();

    public void Show(SelectionResult selection, TranslationResult translation, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX = 96, uint dpiY = 96)
    {
        ShowCount++;
        ShowCalls.Add((selection, translation, monitorId, anchorBox));
        Displayed.TrySetResult();
    }

    public void ShowError(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY, string shortMessage, Guid operationId)
    {
        ShowErrorCount++;
        ShowErrorCalls.Add((monitorId, anchorBox, dpiX, dpiY, shortMessage, operationId));
        Displayed.TrySetResult();
    }

    public void Hide() => HideCount++;
    public void HideAll() => HideAllCount++;
}

public class FakeBlockPopupService : IBlockPopupService
{
    public event EventHandler<Guid>? Dismissed;
    public int ShowCount { get; private set; }
    public int HideAllCount { get; private set; }
    public int ShowErrorCount { get; private set; }
    public int MarkCompletedCount { get; private set; }
    public int StreamingStartCount { get; private set; }
    public Guid StreamingOperationId { get; private set; }
    public List<string> AppendedChunks { get; } = new();
    public List<(BlockSelectionResult Block, TranslationResult Trans, MonitorId Monitor, PhysicalRect Box, uint DpiX, uint DpiY)> ShowCalls { get; } = new();
    public List<(MonitorId Monitor, PhysicalRect Box, uint DpiX, uint DpiY, string Msg, Guid OpId)> ShowErrorCalls { get; } = new();

    public void Show(BlockSelectionResult blockSelection, TranslationResult translation, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY)
    {
        ShowCount++;
        ShowCalls.Add((blockSelection, translation, monitorId, anchorBox, dpiX, dpiY));
    }

    public void ShowStreamingStart(BlockSelectionResult blockSelection, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY)
    {
        StreamingStartCount++;
        StreamingOperationId = blockSelection.OperationId;
    }

    public void AppendChunk(string delta)
    {
        AppendedChunks.Add(delta);
    }

    public void ShowError(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY, string shortMessage, Guid operationId)
    {
        ShowErrorCount++;
        ShowErrorCalls.Add((monitorId, anchorBox, dpiX, dpiY, shortMessage, operationId));
    }

    public void HideAll() => HideAllCount++;

    public void MarkStreamCompleted() => MarkCompletedCount++;

    public void RaiseDismissed(Guid operationId) => Dismissed?.Invoke(this, operationId);
}

public class FakeEscHook : IEscHook
{
    public event EventHandler? EscPressed;
    public int RaiseCount { get; private set; }

    public void RaiseEscPressed()
    {
        RaiseCount++;
        EscPressed?.Invoke(this, EventArgs.Empty);
    }
}

public static class CoordinatorTestHelpers
{
    public static WordInteractionCoordinator CreateCoordinator(
        out FakeAppLifecycle appLifecycle,
        out FakeHotkeyBroker broker,
        out FakeCursorService cursor,
        out FakeMonitorService monitors,
        out FakeScreenCapture capture,
        out FakeOcrEngine ocr,
        out FakeWordSelector selector,
        out FakeOverlayService overlay,
        out FakeTranslationRouter translator,
        out FakePopupService popup)
    {
        appLifecycle = new FakeAppLifecycle();
        broker = new FakeHotkeyBroker();
        cursor = new FakeCursorService();
        monitors = new FakeMonitorService();
        capture = new FakeScreenCapture();
        ocr = new FakeOcrEngine();
        selector = new FakeWordSelector();
        overlay = new FakeOverlayService();
        translator = new FakeTranslationRouter();
        popup = new FakePopupService();

        var settings = Options.Create(new AppSettings { TargetLanguage = "zh-CN" });
        var logger = NullLogger<WordInteractionCoordinator>.Instance;

        return new WordInteractionCoordinator(
            appLifecycle, broker, cursor, monitors, capture, ocr, selector, overlay, translator, popup, settings, logger);
    }

    public static async Task RunWordPipelineUntil(
        WordInteractionCoordinator coord,
        FakeHotkeyBroker broker,
        FakeScreenCapture capture,
        FakeOcrEngine? ocr,
        FakeTranslationRouter? translator,
        AppState targetState)
    {
        broker.RaiseHotkeyFired(HotkeyEventType.Word);
        await Task.Delay(10);

        if (targetState >= AppState.Capturing)
        {
            capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
                new PhysicalRect(0, 0, 720, 320), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1")));
            await Task.Delay(10);
        }

        if (ocr != null && targetState >= AppState.Ocr)
        {
            ocr.RecognizeTcs.SetResult(FakeOcrEngine.CreateResult(
                new PhysicalRect(0, 0, 720, 320)));
            await Task.Delay(10);
        }

        if (translator != null && targetState >= AppState.Translating)
        {
            translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", "zh-CN"));
            await Task.Delay(10);
        }
    }

    public static async Task CompleteAll(
        FakeScreenCapture capture,
        FakeOcrEngine ocr,
        FakeTranslationRouter translator,
        AppSettings settings)
    {
        if (!capture.CaptureAroundTcs.Task.IsCompleted)
            capture.CaptureAroundTcs.SetResult(FakeScreenCapture.CreateFrame(
                new PhysicalRect(0, 0, 720, 320), new MonitorId(new IntPtr(1), @"\\.\DISPLAY1")));
        await Task.Delay(5);

        if (!ocr.RecognizeTcs.Task.IsCompleted)
            ocr.RecognizeTcs.SetResult(FakeOcrEngine.CreateResult(
                new PhysicalRect(0, 0, 720, 320)));
        await Task.Delay(5);

        if (!translator.TranslateWordTcs.Task.IsCompleted)
            translator.TranslateWordTcs.SetResult(FakeTranslationRouter.CreateResult("hello", settings.TargetLanguage));
        await Task.Delay(5);
    }

    public static async Task WaitForState(WordInteractionCoordinator coord, AppState target, int timeoutMs = 2000)
    {
        using var cts = new CancellationTokenSource(timeoutMs);
        while (coord.State != target && !cts.IsCancellationRequested)
        {
            await Task.Delay(10, cts.Token);
        }
    }
}

public class FakeStatusIndicatorService : IStatusIndicatorService
{
    public int ShowCount { get; private set; }
    public int UpdateCount { get; private set; }
    public int HideCount { get; private set; }
    public List<string> Messages { get; } = new();
    public List<string> ShowMessages { get; } = new();

    public void Show(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY, string message)
    {
        ShowCount++;
        ShowMessages.Add(message);
        Messages.Add("Show:" + message);
    }

    public void Update(string message)
    {
        UpdateCount++;
        Messages.Add("Update:" + message);
    }

    public void Hide()
    {
        HideCount++;
        Messages.Add("Hide");
    }
}
