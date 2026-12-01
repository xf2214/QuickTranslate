using System.Windows.Threading;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Windows;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;
using QuickTranslate.App.Coordination;
using QuickTranslate.Platform.Win32;
using QuickTranslate.TextToSpeech;

namespace QuickTranslate.App.Services;

public class WpfBlockPopupService : IBlockPopupService
{
    // 节流间隔：流式 chunk 高频时周期性增长，避免每 chunk 都重排造成抖动与布局风暴
    private const int GrowthResizeThrottleMs = 100;

    private readonly IDpiMapper _dpiMapper;
    private readonly IMonitorService _monitorService;
    private readonly IOptions<AppSettings> _appSettings;
    private readonly ITextToSpeechService? _textToSpeech;
    private readonly ISelectionOverlayService? _overlayService;
    private readonly IPointerPressSource? _pointerPressSource;
    private BlockPopupWindow? _window;
    private MonitorId _lastMonitorId = MonitorId.Empty;
    private uint _lastDpiX;
    private uint _lastDpiY;
    private Guid? _shownOperationId;

    public event EventHandler<Guid>? Dismissed;

    // 粘性重定位上下文：记录上次放置的锚点/工作区/矩形，供流式增长时同侧延伸
    private PhysicalRect _lastAnchorBox;
    private PhysicalRect _lastWorkArea;
    private PhysicalRect _lastPlacedRect;
    private bool _hasPlacementContext;

    // 节流+尾沿：持续流式时周期性增长，而非纯防抖的"停才动"
    private DispatcherTimer? _growthResizeTimer;
    private bool _resizePending;
    private long _lastResizeAppliedTicks; // Environment.TickCount64

    public WpfBlockPopupService(IDpiMapper dpiMapper, IMonitorService monitorService, IOptions<AppSettings> appSettings,
        ITextToSpeechService? textToSpeech = null, ISelectionOverlayService? overlayService = null,
        IPointerPressSource? pointerPressSource = null)
    {
        _dpiMapper = dpiMapper;
        _monitorService = monitorService;
        _appSettings = appSettings;
        _textToSpeech = textToSpeech;
        _overlayService = overlayService;
        _pointerPressSource = pointerPressSource;
    }

    /// <summary>弹窗退场即藏选区：关闭按钮/5s 超时/服务收起全经窗口 HideWithFade 触发。</summary>
    private void OnWindowDismissed(object? sender, EventArgs e)
    {
        var operationId = _shownOperationId;
        _shownOperationId = null;
        StopGrowthTimer();
        _hasPlacementContext = false;
        _overlayService?.HideAll();
        if (operationId.HasValue)
            Dismissed?.Invoke(this, operationId.Value);
    }

    private static void RunOnUi(Action a)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (dispatcher == null)
        {
            throw new InvalidOperationException(
                "No WPF dispatcher is available (both Application.Current and Dispatcher.CurrentDispatcher are null). " +
                "WPF UI services cannot operate on an MTA thread without a host Application instance.");
        }

        if (dispatcher.CheckAccess()) a();
        else dispatcher.Invoke(DispatcherPriority.Normal, a);
    }

    /// <summary>WorkArea 物理像素转 DIP 尺寸，供 Estimator 估算使用。</summary>
    private static (double wDip, double hDip) GetWorkAreaDipSize(PhysicalRect workArea, uint dpiX, uint dpiY)
    {
        return (workArea.Width * 96.0 / dpiX, workArea.Height * 96.0 / dpiY);
    }

    private void EnsureWindow(MonitorId monitorId, uint dpiX, uint dpiY)
    {
        bool monitorChanged = _lastMonitorId != monitorId;
        bool dpiChanged = !PerMonitorDpiHelpers.AreClose(_lastDpiX, dpiX) || !PerMonitorDpiHelpers.AreClose(_lastDpiY, dpiY);

        if (_window != null && (monitorChanged || dpiChanged))
        {
            // 窗口重建前退订，避免旧窗口泄漏事件持有
            _window.ContentGrew -= OnWindowContentGrew;
            _window.SourceExpansionChanged -= OnWindowSourceExpansionChanged;
            _window.Dismissed -= OnWindowDismissed;
            StopGrowthTimer();
            _hasPlacementContext = false;
            _window.Close();
            _window = null;
        }

        if (_window == null)
        {
            _window = new BlockPopupWindow();
            _window.ContentGrew += OnWindowContentGrew;
            _window.SourceExpansionChanged += OnWindowSourceExpansionChanged;
            _window.Dismissed += OnWindowDismissed;
            PopupAutoHide.DismissOnOutsideClick(_window, _pointerPressSource, () => _appSettings.Value.CloseOnOutsideClick);
            _lastMonitorId = monitorId;
            _lastDpiX = dpiX;
            _lastDpiY = dpiY;
        }
        else
        {
            _lastMonitorId = monitorId;
            _lastDpiX = dpiX;
            _lastDpiY = dpiY;
        }
    }

    public void Show(BlockSelectionResult blockSelection, TranslationResult translation, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY)
    {
        RunOnUi(() => ShowCore(monitorId, anchorBox, dpiX, dpiY,
            blockSelection.OperationId, blockSelection.BlockText, blockSelection.SelectedLines?.Count ?? 0,
            completedTranslation: translation.FullTranslation ?? string.Empty));
    }

    public void ShowStreamingStart(BlockSelectionResult blockSelection, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY)
    {
        RunOnUi(() => ShowCore(monitorId, anchorBox, dpiX, dpiY,
            blockSelection.OperationId, blockSelection.BlockText, blockSelection.SelectedLines?.Count ?? 0));
    }

    public void ShowError(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY, string shortMessage, Guid operationId)
    {
        RunOnUi(() => ShowCore(monitorId, anchorBox, dpiX, dpiY, operationId, null, 0, error: shortMessage));
    }

    private void ShowCore(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY,
        Guid operationId, string? sourceText, int sourceLineCount, string? completedTranslation = null, string? error = null)
    {
        StopGrowthTimer();
        _hasPlacementContext = false;
        _lastResizeAppliedTicks = 0;
        EnsureWindow(monitorId, dpiX, dpiY);

        var monitorInfo = _monitorService.EnumerateMonitors().FirstOrDefault(m => m.Id == monitorId)
                         ?? _monitorService.TryGetPrimary()
                         ?? new MonitorInfo(monitorId, string.Empty, PhysicalRect.Fallback1080p,
                             PhysicalRect.Fallback1080p, dpiX, dpiY, true);

        var window = _window!;
        var settings = _appSettings.Value;
        bool detailed = !string.Equals(settings.PopupDisplayStyle, "compact", StringComparison.OrdinalIgnoreCase);
        window.ApplyDisplayMode(detailed);
        window.ResetContent(sourceText);
        window.UpdateHeader(sourceLineCount);
        window.ApplyTextToSpeech(_textToSpeech, error is null && settings.EnableTextToSpeech, settings.TargetLanguage);
        if (error is not null)
        {
            window.ShowError(error);
        }
        else if (completedTranslation is not null)
        {
            window.AppendChunk(completedTranslation, followScroll: false);
            window.MarkStreamCompleted();
        }

        var (workWidth, workHeight) = GetWorkAreaDipSize(monitorInfo.WorkArea, dpiX, dpiY);
        var (estW, estH) = PopupSizeEstimator.EstimateBlockPopupSize(
            sourceText, window.DisplayText, workWidth, workHeight, detailed);
        var preferred = new PhysicalSize(
            (int)Math.Round(estW * dpiX / 96.0),
            (int)Math.Round(estH * dpiY / 96.0));
        var physicalRect = PopupPlacement.Place(anchorBox, monitorInfo.WorkArea, preferred);

        _lastAnchorBox = anchorBox;
        _lastWorkArea = monitorInfo.WorkArea;
        _lastPlacedRect = physicalRect;
        _hasPlacementContext = true;
        _shownOperationId = operationId;

        bool wasVisible = window.IsVisible;
        WindowPhysicalPlacement.SetPhysicalBounds(window, physicalRect, dpiX, dpiY, topmost: false, showIfHidden: true);
        if (wasVisible)
        {
            window.ReplayEntry();
        }
    }

    public void AppendChunk(string delta)
    {
        RunOnUi(() => _window?.AppendChunk(delta));
    }


    public void MarkStreamCompleted()
    {
        RunOnUi(() => _window?.MarkStreamCompleted());
    }

    public void HideAll()
    {
        RunOnUi(HideAllCore);
    }

    private void HideAllCore()
    {
        StopGrowthTimer();
        _hasPlacementContext = false;
        _shownOperationId = null;
        _window?.HideWithFade();
    }

    // ===== 流式粘性重算 =====

    /// <summary>
    /// 纯几何重算：按当前源文+译文估算 DIP 尺寸，转物理像素后用 PlaceSticky 同侧延伸。
    /// 不触碰任何 UI 属性，可单元测试。
    /// </summary>
    internal static PhysicalRect ComputeStickyResize(
        PhysicalRect anchorBox, PhysicalRect monitorWorkArea,
        string? sourceText, string? fullTranslationDisplayText,
        double workAreaWidthDip, double workAreaHeightDip,
        uint dpiX, uint dpiY, PhysicalRect lastPlacedRect, bool detailed = true, bool sourceExpanded = false,
        bool allowHeightShrink = false)
    {
        var (estW, estH) = PopupSizeEstimator.EstimateBlockPopupSize(
            sourceText, fullTranslationDisplayText,
            workAreaWidthDip, workAreaHeightDip, detailed, sourceExpanded);

        var preferredWidth = Math.Max(lastPlacedRect.Width, (int)Math.Round(estW * dpiX / 96.0));
        var preferredHeight = (int)Math.Round(estH * dpiY / 96.0);
        if (!allowHeightShrink)
        {
            preferredHeight = Math.Max(lastPlacedRect.Height, preferredHeight);
        }

        var preferred = new PhysicalSize(preferredWidth, preferredHeight);
        return PopupPlacement.PlaceSticky(anchorBox, monitorWorkArea, preferred, lastPlacedRect);
    }

    private void OnWindowSourceExpansionChanged(object? sender, EventArgs e)
    {
        StopGrowthTimer();
        ApplyGrowthResize(allowHeightShrink: true);
    }


    private void OnWindowContentGrew(object? sender, EventArgs e)
    {
        // 护栏：窗口未就绪或上下文缺失时忽略（ShowCore 首次填充未 Show 前也会触发，由 IsVisible 天然过滤）
        if (_window == null || !_window.IsVisible || !_hasPlacementContext)
        {
            return;
        }

        long now = Environment.TickCount64;
        long elapsed = now - _lastResizeAppliedTicks;

        // 节流+尾沿：高频流式时周期性增长，而非纯防抖只在末尾动一次
        if (elapsed >= GrowthResizeThrottleMs)
        {
            ApplyGrowthResize();
            _lastResizeAppliedTicks = Environment.TickCount64;
        }
        else if (!_resizePending)
        {
            _resizePending = true;
            long remaining = GrowthResizeThrottleMs - elapsed;
            if (remaining <= 0) remaining = GrowthResizeThrottleMs;
            _growthResizeTimer ??= new DispatcherTimer();
            _growthResizeTimer.Interval = TimeSpan.FromMilliseconds(remaining);
            _growthResizeTimer.Tick += OnGrowthResizeTimerTick;
            _growthResizeTimer.Start();
        }
    }

    private void OnGrowthResizeTimerTick(object? sender, EventArgs e)
    {
        StopGrowthTimer();
        _resizePending = false;
        _lastResizeAppliedTicks = Environment.TickCount64;
        ApplyGrowthResize();
    }

    private void StopGrowthTimer()
    {
        if (_growthResizeTimer != null)
        {
            _growthResizeTimer.Stop();
            _growthResizeTimer.Tick -= OnGrowthResizeTimerTick;
            // 保留实例复用，避免高频创建
        }
        _resizePending = false;
    }

    private void ApplyGrowthResize(bool allowHeightShrink = false)
    {
        if (_window == null || !_hasPlacementContext) return;

        var (workWdip, workHdip) = GetWorkAreaDipSize(_lastWorkArea, _lastDpiX, _lastDpiY);
        var newRect = ComputeStickyResize(
            _lastAnchorBox, _lastWorkArea,
            _window.CurrentSourceText, _window.DisplayText,
            workWdip, workHdip,
            _lastDpiX, _lastDpiY, _lastPlacedRect, _window.IsDetailed, _window.IsSourceExpanded,
            allowHeightShrink);

        if (newRect == _lastPlacedRect)
        {
            return;
        }


        var dipRect = _dpiMapper.ToDip(newRect, _lastDpiX, _lastDpiY);

        // 与当前窗口 DIP 几何比较，无变化则跳过，避免重复布局
        bool sameLeft = Math.Abs(_window.Left - dipRect.X) <= 0.5;
        bool sameTop = Math.Abs(_window.Top - dipRect.Y) <= 0.5;
        bool sameW = Math.Abs(_window.Width - dipRect.Width) <= 0.5;
        bool sameH = Math.Abs(_window.Height - dipRect.Height) <= 0.5;
        if (sameLeft && sameTop && sameW && sameH)
        {
            return;
        }

        // 物理像素定位（流式增长重算）：绕开 DIP 换算的 DPI 认知时序问题
        WindowPhysicalPlacement.SetPhysicalBounds(_window, newRect, _lastDpiX, _lastDpiY, padDip: 0, topmost: false);
        _lastPlacedRect = newRect;
    }
}
