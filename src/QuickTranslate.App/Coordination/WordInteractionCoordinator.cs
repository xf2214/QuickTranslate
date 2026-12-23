using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Capture;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Ocr;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.App.Coordination;

public class WordInteractionCoordinator : IInteractionCoordinator
{
    public class OperationSlot
    {
        public Guid Id { get; }
        public CancellationTokenSource Cts { get; }
        public CancellationToken Token { get; }
        public AppState State { get; set; }

        public OperationSlot(Guid id, CancellationTokenSource cts, AppState state)
        {
            Id = id;
            Cts = cts;
            Token = cts.Token;
            State = state;
        }
    }

    private readonly IAppLifecycle _appLifecycle;
    private readonly IHotkeyBroker _hotkeyBroker;
    private readonly ICursorService _cursorService;
    private readonly IMonitorService _monitorService;
    private readonly IScreenCapture _captureService;
    private readonly IOcrEngine _ocrEngine;
    private readonly IWordSelector _wordSelector;
    private readonly ISelectionOverlayService _overlayService;
    private readonly ITranslationRouter _translationRouter;
    private readonly IWordPopupService _popupService;
    private readonly IStatusIndicatorService? _statusIndicator;
    private readonly IOptions<AppSettings> _settings;
    private readonly ILogger<WordInteractionCoordinator> _logger;
    private readonly ISelectedTextProbe? _selectedTextProbe;
    private readonly InteractionSession _session;

    private volatile OperationSlot? _current;

    // 翻译前让选定框至少可见的时长（毫秒）：本地词典/缓存瞬时翻译时，
    // 若不等一拍就弹结果，用户会完全看不到“指示翻译范围”的选定框。
    private const int SelectionHoldMs = 250;

    // 选定框自动消失时长见 SelectionOptions.SelectionAutoHideMs（Word/Block 共用，测试可反射调小）。

    // 截图范围按"15 个词宽 × 4 行高"估算：OCR 前未知真实行高，先用行高估值起捕，
    // OCR 后若选词触碰截图边缘（可能被截断），用识别到的实际行高重新算尺寸再抓一次。
    private const int TargetWordCount = 15;
    private const int TargetLineCount = 4;
    // 96-DPI 基准估算行高（物理像素）：高 DPI 屏（150%/200% 缩放）上文字物理尺寸同比放大，
    // 运行时经 DpiScale.Px 按 monitorInfo.DpiY 缩放后再使用，否则首捕范围/焦点带偏小
    private const int EstimatedLineHeight = 20;
    private const double AvgWordWidthPerLineHeight = 0.62;
    // 96-DPI 基准触边判定裕度（物理像素），运行时按各轴 DPI 缩放
    private const int EdgeClipMargin = 10;

    // 首捕宽度系数：估行高 20px 对大字号/网页标题严重偏小（日志实测行框 30-38px），
    // 首捕宽 186px 几乎必然横向截断——日志中每次首捕都触发 clipped 重试（二次 OCR
    // 延迟翻倍），且截边字形产生 'Tra'/'QkTransa' 类碎片词。首捕宽度加倍后绝大多数
    // 场景一轮完成；重抓逻辑仍以实际行高兜底，只增不减。
    private const double InitialCaptureWidthFactor = 2.0;

    private static PhysicalSize WordCaptureSize(int lineHeight)
    {
        int width = (int)Math.Round(TargetWordCount * AvgWordWidthPerLineHeight * lineHeight);
        int height = TargetLineCount * lineHeight;
        return new PhysicalSize(Math.Max(1, width), Math.Max(1, height));
    }

    public AppState State { get; private set; } = AppState.Idle;

    public OperationSlot? CurrentSlot => _current;

    public WordInteractionCoordinator(
        IAppLifecycle appLifecycle,
        IHotkeyBroker hotkeyBroker,
        ICursorService cursorService,
        IMonitorService monitorService,
        IScreenCapture captureService,
        IOcrEngine ocrEngine,
        IWordSelector wordSelector,
        ISelectionOverlayService overlayService,
        ITranslationRouter translationRouter,
        IWordPopupService popupService,
        IOptions<AppSettings> settings,
        ILogger<WordInteractionCoordinator> logger,
        IStatusIndicatorService? statusIndicator = null,
        ISelectedTextProbe? selectedTextProbe = null,
        InteractionSession? session = null)
    {
        _appLifecycle = appLifecycle;
        _hotkeyBroker = hotkeyBroker;
        _cursorService = cursorService;
        _monitorService = monitorService;
        _captureService = captureService;
        _ocrEngine = ocrEngine;
        _wordSelector = wordSelector;
        _overlayService = overlayService;
        _translationRouter = translationRouter;
        _popupService = popupService;
        _statusIndicator = statusIndicator;
        _settings = settings;
        _logger = logger;
        _session = session ?? new InteractionSession();

        _selectedTextProbe = selectedTextProbe;
        _hotkeyBroker.HotkeyFired += OnHotkeyFired;
    }

    private void OnHotkeyFired(object? sender, HotkeyEvent e)
    {
        HandleHotkey(e);
    }

    public void HandleHotkey(HotkeyEvent hotkeyEvent)
    {
        if (_appLifecycle.IsPaused &&
            (hotkeyEvent.Type == HotkeyEventType.Word || hotkeyEvent.Type == HotkeyEventType.Block))
        {
            if (_logger.IsEnabled(LogLevel.Debug))
                _logger.LogDebug("App paused, ignoring hotkey {Type}", hotkeyEvent.Type);
            return;
        }

        switch (hotkeyEvent.Type)
        {
            case HotkeyEventType.Word:
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("Word hotkey received at {Timestamp}, starting word pipeline", hotkeyEvent.Timestamp);
                // try 内已处理业务异常；此处只兜 try 之前的前置代码（定位/建槽/指示器），避免 UnobservedTaskException
                _ = RunWordPipeline().ContinueWith(t =>
                {
                    try { _logger.LogDebug(t.Exception, "[WordCoord] Pipeline faulted before handler (non-fatal)"); } catch { }
                }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                break;
            case HotkeyEventType.Block:
                // Block 热键独立由 AppHost.WireBlockHotkey 订阅 broker.HotkeyFired 并调用
                // BlockInteractionCoordinator.RunBlockPipeline()。
                // 这里留空是为了避免 WordCoord / BlockCoord 重复触发 Block 流程。
                break;
            case HotkeyEventType.Escape:
                CancelAll(returnIdle: true);
                break;
        }
    }

    private async Task RunWordPipeline()
    {
        var cursor = _cursorService.GetPhysicalCursorPos();
        var monitorInfo = _monitorService.TryGetMonitorFromPoint(cursor)
                          ?? _monitorService.TryGetPrimary()
                          ?? throw new InvalidOperationException("No monitor available");

        var dpiX = monitorInfo.DpiX;
        var dpiY = monitorInfo.DpiY;
        var mid = monitorInfo.Id;
        PhysicalRect? selectionBox = null;
        PhysicalRect? captureRegion = null;

        var newSlot = new OperationSlot(Guid.NewGuid(), new CancellationTokenSource(), AppState.Capturing);
        _session.Begin(this, () => ClearWordOperation(returnIdle: true), () =>
        {
            _current = newSlot;
            SetState(newSlot, AppState.Capturing);
            _statusIndicator?.Show(mid, new PhysicalRect(cursor.X - 4, cursor.Y - 4, 8, 8), dpiX, dpiY, "正在识别…");
        });

        try
        {
            // 选中文本预探测放在截屏之前：若用户已显式选中文本（浏览器/编辑器等支持 UIA 的场景），
            // 可零 OCR 误差直接取词，跳过截屏/OCR/选词全链路，节省数百毫秒并避免识别偏差。
            SelectionResult? probeSel = await TryProbeWordAsync(newSlot, cursor).ConfigureAwait(false);
            if (probeSel != null)
            {
                if (IsStaleOrCanceled(newSlot)) return;
                // 选中文本命中：跳过截屏/OCR/选词，也跳过 250ms hold（用户显式选中无需展示识别范围）
                Commit(newSlot, () => _overlayService.Show(probeSel.Box, mid, dpiX, dpiY));
                selectionBox = probeSel.Box;
                long overlayShownAt = Environment.TickCount64;
                if (IsStaleOrCanceled(newSlot)) return;
                await TranslateAndDisplayWordAsync(newSlot, probeSel, mid, dpiX, dpiY, overlayShownAt, skipHold: true).ConfigureAwait(false);
                return;
            }
            if (IsStaleOrCanceled(newSlot)) return;

            // ===== 截图 + OCR + 选词（最多两次：首次按估值行高，触边时用实际行高扩大重抓）=====
            // 高 DPI 屏：96-DPI 基准常量按监视器 DPI 缩放，保证首捕范围/焦点带/触边裕度的
            // 逻辑大小与 96-DPI 屏一致（96 DPI 下缩放系数为 1，行为不变）
            int estLineHeight = DpiScale.Px(EstimatedLineHeight, dpiY);
            int clipMarginX = DpiScale.Px(EdgeClipMargin, dpiX);
            int clipMarginY = DpiScale.Px(EdgeClipMargin, dpiY);
            var monitorBounds = monitorInfo.Bounds;

            SelectionResult sel;
            PhysicalSize? retrySize = null;
            int retryLineHeight = estLineHeight;
            var initialSize = WordCaptureSize(estLineHeight);
            using (var firstFrame = await _captureService.CaptureAroundAsync(
                cursor,
                new PhysicalSize(
                    (int)Math.Round(initialSize.Width * InitialCaptureWidthFactor),
                    initialSize.Height),
                newSlot.Token).ConfigureAwait(false))
            {
                captureRegion = firstFrame.Region;
                if (IsStaleOrCanceled(newSlot)) return;

                Commit(newSlot, () =>
                {
                    _overlayService.Show(firstFrame.Region, mid, dpiX, dpiY, preview: true);
                    SetState(newSlot, AppState.Ocr);
                });
                var ocr = await RecognizeWordInBackgroundAsync(firstFrame, cursor, estLineHeight, newSlot.Token).ConfigureAwait(false);
                if (IsStaleOrCanceled(newSlot)) return;

                Commit(newSlot, () => SetState(newSlot, AppState.Selecting));
                sel = _wordSelector.SelectWord(ocr, cursor, null);
                LogWordSelection(sel, cursor, dpiX, dpiY, ocr.Lines.Count, captureRegion, "first");
                if (IsStaleOrCanceled(newSlot)) return;

                // 重抓触发条件：
                //   1) 选词框触碰截图边缘 —— 词被截断（日志实测：长标识符被截成 'tions.cs' 等后缀片段）；
                //   2) 未识别到任何文字 —— 范围可能太小错过文本；
                //   3) 选框明显偏离光标且光标附近的行触碰截图边缘 —— 光标下的词被截断/漏检，
                //      选择器退而选了邻近词（段落首尾常见：首词/末词贴截图边缘），扩大后重抓。
                // 扩大策略：触边方向尺寸翻倍（未识别到则双向翻倍），并以实际行高重算尺寸为下限，
                // 保证重抓范围只增不减（旧实现小字号时重算尺寸反而更小，截断永远修不好）。
                var region = firstFrame.Region;
                var anchorLine = GetLineAtAnchor(ocr, cursor);
                int anchorLineHeight = anchorLine?.Box.Height ?? estLineHeight;
                bool expandW = sel.NoTextFound || TouchesHorizontalEdge(sel.Box, region, monitorBounds, clipMarginX);
                bool expandH = sel.NoTextFound || TouchesVerticalEdge(sel.Box, region, monitorBounds, clipMarginY);
                if (!sel.NoTextFound && anchorLine != null && CursorOffSelection(sel.Box, cursor, anchorLineHeight))
                {
                    expandW |= TouchesHorizontalEdge(anchorLine.Box, region, monitorBounds, clipMarginX);
                    expandH |= TouchesVerticalEdge(anchorLine.Box, region, monitorBounds, clipMarginY);
                }
                if (expandW || expandH)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                        _logger.LogDebug(
                            "WordRetry: expandWidth={ExpandWidth} expandHeight={ExpandHeight} noText={NoText}",
                            expandW, expandH, sel.NoTextFound);
                    var computed = WordCaptureSize(anchorLineHeight);
                    retrySize = new PhysicalSize(
                        Math.Max(expandW ? region.Width * 2 : region.Width, computed.Width),
                        Math.Max(expandH ? region.Height * 2 : region.Height, computed.Height));
                    retryLineHeight = Math.Max(estLineHeight, anchorLineHeight);
                }
            }

            if (retrySize is { } size)
            {
                using var retryFrame = await _captureService.CaptureAroundAsync(
                    cursor, size, newSlot.Token).ConfigureAwait(false);
                if (IsStaleOrCanceled(newSlot)) return;

                Commit(newSlot, () => _overlayService.Show(retryFrame.Region, mid, dpiX, dpiY, preview: true));

                var retryOcr = await RecognizeWordInBackgroundAsync(retryFrame, cursor, retryLineHeight, newSlot.Token).ConfigureAwait(false);
                if (IsStaleOrCanceled(newSlot)) return;

                var retrySelection = _wordSelector.SelectWord(retryOcr, cursor, null);
                LogWordSelection(retrySelection, cursor, dpiX, dpiY, retryOcr.Lines.Count, retryFrame.Region, "retry");
                if (IsStaleOrCanceled(newSlot)) return;
                if (ShouldUseRecapturedWord(sel, retrySelection, cursor, captureRegion.Value))
                {
                    sel = retrySelection;
                    captureRegion = retryFrame.Region;
                }
            }

            if (sel.NoTextFound && _settings.Value.EnableSelectedTextProbe && _selectedTextProbe != null)
            {
                var fallback = await TryProbeWordAsync(newSlot, cursor, atPoint: true).ConfigureAwait(false);
                if (IsStaleOrCanceled(newSlot)) return;
                if (fallback != null) sel = fallback;
            }
            if (sel.NoTextFound)
            {
                ShowFailure(newSlot, mid, captureRegion, dpiX, dpiY,
                    "未检测到可翻译的文字，请将鼠标移到文字上再按单词快捷键");
                return;
            }

            // 显示前先钳制到截图区域内：选词框坐标来自 OCR 估算，
            // 不允许超出用户刚看到的虚线范围框，避免“框比截图范围还大”的观感。
            if (captureRegion.HasValue)
            {
                sel = sel with { Box = ClampToRegion(sel.Box, captureRegion.Value) };
            }

            Commit(newSlot, () =>
            {
                SetState(newSlot, AppState.OverlayVisible);
                _overlayService.Show(sel.Box, mid, dpiX, dpiY);
            });
            selectionBox = sel.Box;
            long overlayShownAt2 = Environment.TickCount64;

            if (IsStaleOrCanceled(newSlot)) return;

            await TranslateAndDisplayWordAsync(newSlot, sel, mid, dpiX, dpiY, overlayShownAt2, skipHold: false).ConfigureAwait(false);
        }
        catch (TranslationException te)
        {
            _logger.LogWarning("Word pipeline translation error: Code={Code}, Message={Message}", te.ErrorCode, te.Message);
            ShowFailure(newSlot, mid, selectionBox ?? captureRegion, dpiX, dpiY, TranslationErrorMessage.ForCode(te.ErrorCode));
        }
        catch (OcrException oex) when (oex.ErrorCode == OcrErrorCode.Cancelled)
        {
            _logger.LogDebug("Operation {Id} OCR cancelled", newSlot.Id);
            Commit(newSlot, () => CancelAll(returnIdle: true));
        }
        catch (OcrException oex)
        {
            _logger.LogError(oex, "Word pipeline OCR error: Code={Code}", oex.ErrorCode);
            var box = selectionBox ?? captureRegion ?? new PhysicalRect(cursor.X - 4, cursor.Y - 4, 8, 8);
            ShowFailure(newSlot, mid, box, dpiX, dpiY, OcrFailureMessage.ForCode(oex.ErrorCode));
        }
        catch (OperationCanceledException)
        {
            _logger.LogDebug("Operation {Id} cancelled", newSlot.Id);
            Commit(newSlot, () => CancelAll(returnIdle: true));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Word pipeline error");
            ShowFailure(newSlot, mid, selectionBox ?? captureRegion, dpiX, dpiY, "翻译失败，请稍后再试");
        }
    }

    private void ShowFailure(OperationSlot slot, MonitorId monitor, PhysicalRect? box, uint dpiX, uint dpiY, string message)
    {
        Commit(slot, () =>
        {
            _overlayService.HideAll();
            _statusIndicator?.Hide();
            if (box is { } anchor)
                _popupService.ShowError(monitor, anchor, dpiX, dpiY, message, slot.Id);
            else
                _popupService.HideAll();
            SetState(slot, AppState.Idle);
        });
    }

    private async Task<SelectionResult?> TryProbeWordAsync(OperationSlot slot, PhysicalPoint cursor, bool atPoint = false)
    {
        if (!_settings.Value.EnableSelectedTextProbe || _selectedTextProbe is null) return null;
        try
        {
            var result = atPoint
                ? await _selectedTextProbe.ProbeWordAtPointAsync(cursor, slot.Token).ConfigureAwait(false)
                : await _selectedTextProbe.ProbeAsync(cursor, slot.Token).ConfigureAwait(false);
            if (result is null) return null;
            if (atPoint && (result.LineRects.Count != 1 || !result.LineRects[0].Contains(cursor))) return null;
            var text = SelectedTextProbePolicy.Normalize(result.Text);
            if (!SelectedTextProbePolicy.IsAdoptable(text, SelectedTextProbePolicy.WordModeMaxChars)) return null;
            // 空间相关性校验：文档残留的旧选区远离光标时拒绝采纳，回退 OCR 指向用户正指的词
            if (!SelectedTextProbePolicy.IsSpatiallyRelevant(result.LineRects, result.UnionBox, cursor, wordMode: true))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                    _logger.LogDebug("[Probe] Selection not near cursor, fall back to OCR");
                return null;
            }
            return new SelectionResult(text, text, result.UnionBox, SelectionKind.Word, null, slot.Id);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SelectedText probe failed, fallback to OCR");
            return null;
        }
    }

    private async Task TranslateAndDisplayWordAsync(OperationSlot slot, SelectionResult sel, MonitorId mid, uint dpiX, uint dpiY, long overlayShownAt, bool skipHold)
    {
        if (IsStaleOrCanceled(slot)) return;
        Commit(slot, () =>
        {
            SetState(slot, AppState.Translating);
            _statusIndicator?.Update("正在翻译…");
        });
        var targetLang = ContainsCjk(sel.Text ?? string.Empty) ? "en" : _settings.Value.TargetLanguage;
        var trans = await _translationRouter.TranslateWordAsync(sel.Text ?? "", targetLang, slot.Token).ConfigureAwait(false);
        if (IsStaleOrCanceled(slot)) return;
        if (!skipHold && !trans.FromCache && !trans.FromDictionary)
        {
            long elapsed = Environment.TickCount64 - overlayShownAt;
            int remaining = SelectionHoldMs - (int)elapsed;
            // 分级 hold：缓存/词典命中已在上方短路为 0，在线翻译封顶 120ms（原 250ms，仅 debug 可选）
            remaining = Math.Min(remaining, 120);
            if (remaining > 0)
            {
                try
                {
                    await Task.Delay(remaining, slot.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                if (IsStaleOrCanceled(slot)) return;
            }
        }
        Commit(slot, () =>
        {
            SetState(slot, AppState.Displaying);
            _statusIndicator?.Hide();
            _popupService.Show(sel, trans, mid, sel.Box, dpiX, dpiY);
            ScheduleSelectionAutoHide(slot);
        });
    }

    private bool IsStaleOrCanceled(OperationSlot slot)
    {
        return slot != _current || slot.Token.IsCancellationRequested;
    }

    private void Commit(OperationSlot slot, Action action) => _session.Run(() =>
    {
        if (!IsStaleOrCanceled(slot)) action();
    });

    private void LogWordSelection(SelectionResult sel, PhysicalPoint cursor, uint dpiX, uint dpiY, int lineCount,
        PhysicalRect? captureRegion = null, string phase = "first")
    {
        if (!_logger.IsEnabled(LogLevel.Debug)) return;
        // 诊断日志：记录选词框物理坐标 + DPI + 截图范围，定位"检测/选取位置不准"问题
        string capture = captureRegion.HasValue
            ? $"{captureRegion.Value.X},{captureRegion.Value.Y} {captureRegion.Value.Width}x{captureRegion.Value.Height}"
            : "n/a";
        if (!sel.NoTextFound)
        {
            _logger.LogDebug(
                "WordSelect[{Phase}]: Length={Length} Box=({X},{Y},{W}x{H}) Cursor=({CX},{CY}) DPI=({DX},{DY}) Lines={LC} Capture={CR}",
                phase, sel.Text?.Length ?? 0, sel.Box.X, sel.Box.Y, sel.Box.Width, sel.Box.Height,
                cursor.X, cursor.Y, dpiX, dpiY, lineCount, capture);
        }
        else
        {
            _logger.LogDebug(
                "WordSelect[{Phase}]: NoTextFound Cursor=({CX},{CY}) Lines={LC} Capture={CR}",
                phase, cursor.X, cursor.Y, lineCount, capture);
        }
    }

    private static bool TouchesHorizontalEdge(PhysicalRect box, PhysicalRect region, PhysicalRect bounds, int margin)
    {
        return (region.Left > bounds.Left && box.Left - region.Left < margin) ||
               (region.Right < bounds.Right && region.Right - box.Right < margin);
    }

    private static bool TouchesVerticalEdge(PhysicalRect box, PhysicalRect region, PhysicalRect bounds, int margin)
    {
        return (region.Top > bounds.Top && box.Top - region.Top < margin) ||
               (region.Bottom < bounds.Bottom && region.Bottom - box.Bottom < margin);
    }

    private static bool ShouldUseRecapturedWord(SelectionResult first, SelectionResult retry, PhysicalPoint cursor,
        PhysicalRect firstCapture)
    {
        if (first.NoTextFound) return true;
        if (retry.NoTextFound) return false;

        if (retry.Box.Contains(cursor) || RectDistance(cursor, retry.Box) < RectDistance(cursor, first.Box))
            return true;

        // 边缘补全允许词框略微偏移。确认新框覆盖原词中心，且过截图边缘的一侧补出了缺失的字母。
        var firstCenter = new PhysicalPoint(first.Box.X + first.Box.Width / 2, first.Box.Y + first.Box.Height / 2);
        if (!retry.Box.Contains(firstCenter) || string.IsNullOrEmpty(first.Text) ||
            string.IsNullOrEmpty(retry.Text) || retry.Text.Length <= first.Text.Length)
            return false;

        return (retry.Box.Left < firstCapture.Left && retry.Text.EndsWith(first.Text, StringComparison.OrdinalIgnoreCase)) ||
               (retry.Box.Right > firstCapture.Right && retry.Text.StartsWith(first.Text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 选框是否明显偏离光标：水平容差按行高缩放（行首/行尾指向常略出词框），
    /// 垂直容差给足一行（词框垂直收紧只贴墨水，光标在同行内垂直偏离属正常）。
    /// </summary>
    private static bool CursorOffSelection(PhysicalRect box, PhysicalPoint cursor, int lineHeight)
    {
        int tolX = Math.Max(4, lineHeight / 3);
        int tolY = Math.Max(6, lineHeight);
        bool offX = cursor.X < box.Left - tolX || cursor.X > box.Right + tolX;
        bool offY = cursor.Y < box.Top - tolY || cursor.Y > box.Bottom + tolY;
        return offX || offY;
    }

    /// <summary>
    /// 根据物理距离找到用于判断裁剪边缘和估计重抓尺寸的文字行。
    /// </summary>
    private static OcrLine? GetLineAtAnchor(OcrLayoutResult ocr, PhysicalPoint cursor)
    {
        OcrLine? nearest = null;
        double best = double.MaxValue;
        foreach (var line in ocr.Lines)
        {
            double dist = RectDistance(cursor, line.Box);
            if (dist < best)
            {
                best = dist;
                nearest = line;
            }
        }
        return nearest;
    }

    private static double RectDistance(PhysicalPoint p, PhysicalRect box)
    {
        int dx = 0;
        if (p.X < box.Left) dx = box.Left - p.X;
        else if (p.X >= box.Right) dx = p.X - (box.Right - 1);

        int dy = 0;
        if (p.Y < box.Top) dy = box.Top - p.Y;
        else if (p.Y >= box.Bottom) dy = p.Y - (box.Bottom - 1);

        return Math.Sqrt(dx * dx + dy * dy);
    }

    private static PhysicalRect ClampToRegion(PhysicalRect box, PhysicalRect region)
    {
        int x1 = Math.Max(box.Left, region.Left);
        int y1 = Math.Max(box.Top, region.Top);
        int x2 = Math.Min(box.Right, region.Right);
        int y2 = Math.Min(box.Bottom, region.Bottom);
        if (x2 <= x1 || y2 <= y1) return box;
        return new PhysicalRect(x1, y1, x2 - x1, y2 - y1);
    }

    /// <summary>
    /// Word 模式焦点带：光标 ±1.5 行高（引擎只识别与带相交的行）。
    /// 取词语义上只用光标所在行，容差覆盖行高估值误差与光标在行内的垂直位置；
    /// 不带时扩抓后捕获区内所有行都会跑 rec（实测 ~75ms/行），远行永远不会被选中。
    /// </summary>
    private Task<OcrLayoutResult> RecognizeWordInBackgroundAsync(ScreenFrame frame, PhysicalPoint cursor,
        int lineHeight, CancellationToken ct)
    {
        int half = Math.Max(1, (int)Math.Round(lineHeight * 1.5));
        var band = new PhysicalRect(frame.Region.X, cursor.Y - half, frame.Region.Width, half * 2);
        // A warmed ONNX session can compute inline even through a Task-returning API.
        return Task.Run(() => _ocrEngine.RecognizeWordAsync(frame, cursor, band, ct), ct);
    }

    /// <summary>选定框展示后 SelectionAutoHideMs 自动收起（Popup 保留）；新任务/Esc 会取消。</summary>
    private void ScheduleSelectionAutoHide(OperationSlot slot)
    {
        _ = AutoHideOverlayAsync(slot).ContinueWith(t =>
        {
            try { _logger.LogDebug(t.Exception, "[WordCoord] Auto-hide faulted (non-fatal)"); } catch { }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private async Task AutoHideOverlayAsync(OperationSlot slot)
    {
        try
        {
            await Task.Delay(SelectionOptions.SelectionAutoHideMs, slot.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        Commit(slot, _overlayService.HideAll);
    }

    public void CancelAll(bool returnIdle) => _session.Cancel(this, () => ClearWordOperation(returnIdle));

    private void ClearWordOperation(bool returnIdle)
    {
        var old = _current;
        _current = null;
        if (old != null)
        {
            old.Cts.Cancel();
            old.Cts.Dispose();
        }
        _overlayService.HideAll();
        _statusIndicator?.Hide();
        _popupService.HideAll();
        if (returnIdle)
        {
            SetState(null, AppState.Idle);
        }
    }

    private void SetState(OperationSlot? slot, AppState s)
    {
        State = s;
        if (slot != null) slot.State = s;
        _logger.LogDebug("State -> {S}", s);
    }

    public void ShowTranslationPopup(string sourceText, string translatedText)
    {
    }

    private static bool ContainsCjk(string text)
    {
        foreach (var c in text)
        {
            if (c >= 0x4E00 && c <= 0x9FFF || c >= 0x3400 && c <= 0x4DBF ||
                c >= 0x3040 && c <= 0x30FF || c >= 0xAC00 && c <= 0xD7AF)
                return true;
        }
        return false;
    }

    public void ShowSettingsWindow()
    {
    }
}
