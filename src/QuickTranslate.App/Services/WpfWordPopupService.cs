using System.Windows.Interop;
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

public class WpfWordPopupService : IWordPopupService
{
    private readonly IDpiMapper _dpiMapper;
    private readonly IMonitorService _monitorService;
    private readonly IOptions<AppSettings> _appSettings;
    private readonly ITextToSpeechService? _textToSpeech;
    private readonly ISelectionOverlayService? _overlayService;
    private readonly IPointerPressSource? _pointerPressSource;
    private readonly Dictionary<MonitorId, (WordPopupWindow window, uint dpiX, uint dpiY)> _windows = new();

    public WpfWordPopupService(IDpiMapper dpiMapper, IMonitorService monitorService, IOptions<AppSettings> appSettings,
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

    private WordPopupWindow CreateWindow()
    {
        var window = new WordPopupWindow();
        window.Dismissed += OnWindowDismissed;
        PopupAutoHide.DismissOnOutsideClick(window, _pointerPressSource, () => _appSettings.Value.CloseOnOutsideClick);
        return window;
    }

    /// <summary>弹窗退场即藏选区：关闭按钮/5s 超时/服务收起全经窗口 HideWithFade 触发。</summary>
    private void OnWindowDismissed(object? sender, EventArgs e) => _overlayService?.HideAll();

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

    private static void RunOnUiAsync(Action a)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        if (dispatcher == null)
        {
            throw new InvalidOperationException(
                "No WPF dispatcher is available (both Application.Current and Dispatcher.CurrentDispatcher are null). " +
                "WPF UI services cannot operate on an MTA thread without a host Application instance.");
        }

        if (dispatcher.CheckAccess()) a();
        else _ = dispatcher.InvokeAsync(a, DispatcherPriority.Normal);
    }

    public void Show(SelectionResult selection, TranslationResult translation, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX = 96, uint dpiY = 96)
    {
        // Keep blocking Invoke: Show requires HWND creation + measured placement (Place/Dpi mapping)
        // to complete before callers continue — strict ordering avoids racing Show vs subsequent
        // HideWithFade/ReplayEntry and ensures popup geometry is committed synchronously.
        RunOnUi(() => ShowCore(selection, translation, monitorId, anchorBox, dpiX, dpiY));
    }

    private void ShowCore(SelectionResult selection, TranslationResult translation, MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY)
    {
        bool needsRecreate = true;
        if (_windows.TryGetValue(monitorId, out var entry))
        {
            if (PerMonitorDpiHelpers.AreClose(entry.dpiX, dpiX) && PerMonitorDpiHelpers.AreClose(entry.dpiY, dpiY))
            {
                needsRecreate = false;
            }
            else
            {
                entry.window.Close();
                _windows.Remove(monitorId);
            }
        }

        WordPopupWindow window;
        if (needsRecreate || !_windows.TryGetValue(monitorId, out entry))
        {
            window = CreateWindow();
            _windows[monitorId] = (window, dpiX, dpiY);
        }
        else
        {
            window = entry.window;
            _windows[monitorId] = (window, dpiX, dpiY);
        }

        var monitors = _monitorService.EnumerateMonitors();
        var monitorInfo = monitors.FirstOrDefault(m => m.Id == monitorId)
                          ?? _monitorService.TryGetPrimary()
                          ?? new MonitorInfo(monitorId, string.Empty,
                              PhysicalRect.Fallback1080p,
                              PhysicalRect.Fallback1080p,
                              dpiX, dpiY, true);

        double workAreaWidth = monitorInfo.WorkArea.Width * 96.0 / dpiX;
        double workAreaHeight = monitorInfo.WorkArea.Height * 96.0 / dpiY;
        var displayText = TranslationDisplayFormatter.ForWord(translation.TargetText, translation.FromDictionary);
        var headerForEstimate = BuildHeaderForEstimate(selection.Text, displayText, translation.FromDictionary);
        var (estimatedWidth, _) = PopupSizeEstimator.EstimateWordPopupSize(
            headerForEstimate, displayText, workAreaWidth, workAreaHeight);

        int physicalWidth = Math.Min(monitorInfo.WorkArea.Width, (int)Math.Round(estimatedWidth * dpiX / 96.0));
        window.Width = physicalWidth * 96.0 / dpiX;
        var style = _appSettings.Value.PopupDisplayStyle;
        bool detailed = !string.Equals(style, "compact", StringComparison.OrdinalIgnoreCase);
        window.ApplyDisplayMode(detailed);
        window.ApplyContent(selection, translation);
        window.ApplyTextToSpeech(_textToSpeech, _appSettings.Value.EnableTextToSpeech, _appSettings.Value.TargetLanguage);

        // 先测量释义行和页脚，再用最终尺寸定位，避免换行后的内容被估算高度裁切。
        double height = Math.Clamp(Math.Ceiling(window.MeasureDesiredContentHeight()), window.MinHeight,
            Math.Max(140, workAreaHeight * 0.45));
        int physicalHeight = (int)Math.Ceiling(height * dpiY / 96.0);
        var physicalRect = PopupPlacement.Place(anchorBox, monitorInfo.WorkArea,
            new PhysicalSize(physicalWidth, physicalHeight));
        window.SetLastLayoutDipRect(_dpiMapper.ToDip(physicalRect, dpiX, dpiY));

        bool wasVisible = window.IsVisible;
        WindowPhysicalPlacement.SetPhysicalBounds(window, physicalRect, dpiX, dpiY, topmost: false, showIfHidden: true);
        if (wasVisible)
        {
            // 已可见时复用：取消进行中的退场动画并复播进场
            window.ReplayEntry();
        }
    }

    /// <summary>词典命中的音标行展示在词头行，估算词头宽度/换行时必须把它算进文本。</summary>
    private static string BuildHeaderForEstimate(string? word, string displayText, bool fromDictionary)
    {
        if (string.IsNullOrWhiteSpace(word))
        {
            return string.Empty;
        }

        if (!fromDictionary || displayText.Length == 0)
        {
            return word;
        }

        var nl = displayText.IndexOf('\n');
        var firstLine = (nl > 0 ? displayText[..nl] : displayText).Trim();
        return $"{word}  {firstLine}";
    }

    public void ShowError(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY, string shortMessage, Guid operationId)
    {
        // Keep blocking Invoke for same reason as Show — HWND/placement must be committed
        // synchronously before error state is visible; Hide/Replay ordering depends on it.
        RunOnUi(() => ShowErrorCore(monitorId, anchorBox, dpiX, dpiY, shortMessage, operationId));
    }

    private void ShowErrorCore(MonitorId monitorId, PhysicalRect anchorBox, uint dpiX, uint dpiY, string shortMessage, Guid operationId)
    {
        bool needsRecreate = true;
        if (_windows.TryGetValue(monitorId, out var entry))
        {
            if (PerMonitorDpiHelpers.AreClose(entry.dpiX, dpiX) && PerMonitorDpiHelpers.AreClose(entry.dpiY, dpiY))
            {
                needsRecreate = false;
            }
            else
            {
                entry.window.Close();
                _windows.Remove(monitorId);
            }
        }

        WordPopupWindow window;
        if (needsRecreate || !_windows.TryGetValue(monitorId, out entry))
        {
            window = CreateWindow();
            _windows[monitorId] = (window, dpiX, dpiY);
        }
        else
        {
            window = entry.window;
            _windows[monitorId] = (window, dpiX, dpiY);
        }

        var monitors = _monitorService.EnumerateMonitors();
        var monitorInfo = monitors.FirstOrDefault(m => m.Id == monitorId)
                          ?? _monitorService.TryGetPrimary()
                          ?? new MonitorInfo(monitorId, string.Empty,
                              PhysicalRect.Fallback1080p,
                              PhysicalRect.Fallback1080p,
                              dpiX, dpiY, true);

        int popupPhysicalW = (int)Math.Round(320.0 * dpiX / 96.0);
        int popupPhysicalH = (int)Math.Round(120.0 * dpiY / 96.0);
        var popupPreferredSize = new PhysicalSize(popupPhysicalW, popupPhysicalH);

        var physicalRect = PopupPlacement.Place(anchorBox, monitorInfo.WorkArea, popupPreferredSize);
        var dipRect = _dpiMapper.ToDip(physicalRect, dpiX, dpiY);

        // 物理像素定位：与 ShowCore 同一策略，绕开 DIP 换算的 DPI 认知时序问题
        WindowPhysicalPlacement.SetPhysicalBounds(window, physicalRect, dpiX, dpiY, padDip: 0, topmost: false);
        window.Height = Math.Max(dipRect.Height, 120);

        var style2 = _appSettings.Value.PopupDisplayStyle;
        bool detailed2 = !string.Equals(style2, "compact", StringComparison.OrdinalIgnoreCase);
        window.ApplyDisplayMode(detailed2);
        window.ShowError(shortMessage);
        window.ApplyTextToSpeech(null, false, null);
        window.SetLastLayoutDipRect(dipRect);

        if (!window.IsVisible)
        {
            IntPtr hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                hwnd = new WindowInteropHelper(window).EnsureHandle();
            }
            window.Show();
            WindowPhysicalPlacement.SetPhysicalBounds(window, physicalRect, dpiX, dpiY, padDip: 0, topmost: false);
        }
        else
        {
            // 已可见时复用：取消进行中的退场动画并复播进场
            window.ReplayEntry();
        }
    }

    public void Hide()
    {
        RunOnUiAsync(HideCore);
    }

    private void HideCore()
    {
        foreach (var kvp in _windows)
        {
            kvp.Value.window.HideWithFade();
        }
    }

    public void HideAll()
    {
        RunOnUiAsync(HideAllCore);
    }

    private void HideAllCore()
    {
        foreach (var kvp in _windows)
        {
            kvp.Value.window.HideWithFade();
        }
    }

    public IReadOnlyDictionary<MonitorId, (IntPtr hwnd, DipRect lastDipRect)> Inspect()
    {
        var result = new Dictionary<MonitorId, (IntPtr, DipRect)>();
        foreach (var kvp in _windows)
        {
            IntPtr hwnd = new WindowInteropHelper(kvp.Value.window).Handle;
            result[kvp.Key] = (hwnd, kvp.Value.window.LastLayoutDipRect);
        }
        return result;
    }
}
