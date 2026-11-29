using QuickTranslate.App.Coordination;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Selection;
using QuickTranslate.Core.Translation;
using QuickTranslate.Platform.Win32;
using QuickTranslate.TextToSpeech;

namespace QuickTranslate.App.Windows;

public partial class WordPopupWindow : Window, IFadeOutHideable, IPhysicalPlacementAware
{
    public PhysicalRect? LastPhysicalBox { get; set; }
    public uint LastDpiX { get; set; } = 96;
    public uint LastDpiY { get; set; } = 96;
    public PhysicalRect? LastMonitorBounds { get; set; }
    public double? LastMonitorDipLeft { get; set; }
    public double? LastMonitorDipTop { get; set; }

    public void SetPhysicalPlacement(
        PhysicalRect physicalBounds,
        uint dpiX,
        uint dpiY,
        PhysicalRect? monitorPhysicalBounds = null,
        double? monitorDipLeft = null,
        double? monitorDipTop = null)
    {
        LastPhysicalBox = physicalBounds;
        LastDpiX = dpiX;
        LastDpiY = dpiY;
        LastMonitorBounds = monitorPhysicalBounds;
        LastMonitorDipLeft = monitorDipLeft;
        LastMonitorDipTop = monitorDipTop;
    }
    private static readonly ILogger _logger = LoggingInteractionCoordinatorFactory.CreateLogger<WordPopupWindow>();

    public DipRect LastLayoutDipRect { get; private set; }

    private SelectionResult? _lastSelection;
    private TranslationResult? _lastTranslation;
    // 展示用的格式化译文（音标独立行、释义逐行）；复制按钮与展示保持一致
    private string _displayText = string.Empty;
    private bool _allowActivate;
    private ITextToSpeechService? _textToSpeech;
    private string? _speechLanguage;
    private DispatcherTimer? _copyFeedbackTimer;
    private readonly PopupAutoHideController _autoHide;
    private bool _detailed = true;

    public WordPopupWindow()
    {
        InitializeComponent();

        CopyButton.Click += OnCopyButtonClick;
        DismissButton.Click += OnDismissButtonClick;
        SpeakButton.Click += OnSpeakButtonClick;
        CopyButton.PreviewMouseDown += OnButtonPreviewMouseDown;
        DismissButton.PreviewMouseDown += OnButtonPreviewMouseDown;
        SpeakButton.PreviewMouseDown += OnButtonPreviewMouseDown;
        RootBorder.MouseLeftButtonDown += OnRootBorderMouseLeftButtonDown;

        // 进场动效：每次可见时缩放+淡入（只动画 RootBorder，不动窗口 Opacity）
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue)
            {
                PopupTransition.PlayEntry(RootBorder);
            }
        };

        // 显示策略：翻译结果 5 秒后自动消失（用户点击交互则常驻）
        _autoHide = PopupAutoHide.Attach(this, TimeSpan.FromSeconds(5));
    }

    public void ApplyDisplayMode(bool detailed)
    {
        _detailed = detailed;
        PopupChrome.ApplyFooterMode(SpeakButton, CopyButton, DismissButton, detailed);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        WindowStyleHelper.SetNoActivateToolTopMost(hwnd);

        this.DpiChanged += OnDpiChanged;
    }

    private void OnDpiChanged(object sender, System.Windows.DpiChangedEventArgs e)
    {
        uint newDpiX = (uint)Math.Round(e.NewDpi.PixelsPerInchX);
        uint newDpiY = (uint)Math.Round(e.NewDpi.PixelsPerInchY);
        ApplyDpiConvergence(newDpiX, newDpiY);
    }

    internal void ApplyDpiConvergence(uint newDpiX, uint newDpiY)
    {
        if (!LastPhysicalBox.HasValue) return;

        LastDpiX = newDpiX;
        LastDpiY = newDpiY;

        var (l, t, w, h) = PerMonitorDpiHelpers.ToDip(
            LastPhysicalBox.Value, newDpiX, newDpiY, LastMonitorBounds, LastMonitorDipLeft, LastMonitorDipTop);
        SetLastLayoutDipRect(new DipRect(l, t, w, h));

        WindowPhysicalPlacement.SetPhysicalBounds(
            this,
            LastPhysicalBox.Value,
            newDpiX,
            newDpiY,
            padDip: 0,
            topmost: false,
            setDipSize: true,
            monitorPhysicalBounds: LastMonitorBounds,
            monitorDipLeft: LastMonitorDipLeft,
            monitorDipTop: LastMonitorDipTop);
    }

    public void ApplyContent(SelectionResult sel, TranslationResult trans)
    {
        ResetStyle();
        _lastSelection = sel;
        _lastTranslation = trans;
        _displayText = TranslationDisplayFormatter.ForWord(trans.TargetText, trans.FromDictionary);

        var view = trans.FromDictionary
            ? DictionaryStructuredView.Parse(trans.TargetText)
            : DictionaryStructuredView.TryParseOnline(_displayText);

        WordHeader.Text = sel.Text ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(view?.Phonetic))
        {
            WordHeader.Inlines.Add(new Run("  /" + view.Phonetic + "/")
            {
                FontSize = 13,
                FontWeight = FontWeights.Normal,
                Foreground = PopupChrome.SecondaryText,
            });
        }

        if (view is null)
        {
            TranslationText.Text = _displayText;
        }
        else
        {
            DefinitionRows.ItemsSource = view.Lines;
            DefinitionRows.Visibility = Visibility.Visible;
            TranslationText.Visibility = Visibility.Collapsed;
        }

        if (_detailed)
        {
            MetaRow.Visibility = Visibility.Visible;
            if (trans.FromDictionary)
            {
                PopupChrome.SetMeta(MetaDot, MetaText, PopupChrome.SuccessGreen, "词典");
            }
            else if (trans.FromCache)
            {
                PopupChrome.SetMeta(MetaDot, MetaText, PopupChrome.AccentBlue, "缓存");
            }
            else
            {
                PopupChrome.SetMeta(MetaDot, MetaText, PopupChrome.SecondaryText, "在线");
            }
        }
    }

    public void ShowError(string shortMessage)
    {
        ResetStyle();
        WordHeader.Visibility = Visibility.Collapsed;
        TranslationText.Foreground = PopupChrome.DangerRed;
        TranslationText.Text = shortMessage;
        CopyButton.IsEnabled = false;
    }

    public void ResetStyle()
    {
        _lastSelection = null;
        _lastTranslation = null;
        _displayText = string.Empty;
        WordHeader.Text = string.Empty;
        TranslationText.Text = string.Empty;
        TranslationText.Foreground = PopupChrome.PrimaryText;
        TranslationText.Visibility = Visibility.Visible;
        WordHeader.Visibility = Visibility.Visible;
        MetaRow.Visibility = Visibility.Collapsed;
        DefinitionRows.ItemsSource = null;
        DefinitionRows.Visibility = Visibility.Collapsed;
        CopyButton.IsEnabled = true;

        // 重置复制反馈，避免复用时绿色/已复制状态串台
        _copyFeedbackTimer?.Stop();
        PopupChrome.ApplyCopyFeedback(CopyButton, _detailed, false);
        PlayFeedbackFade(CopyButton);
    }

    /// <summary>带淡出退场的隐藏（自动隐藏/服务收起链路统一入口）。</summary>
    public void HideWithFade()
    {
        if (!IsVisible)
            return;

        // 弹窗消失即联动藏选区：Dismiss/超时/服务收起全走这里，选区不等 3s 自动隐藏
        Dismissed?.Invoke(this, EventArgs.Empty);
        PopupTransition.PlayExit(this, RootBorder);
    }

    /// <summary>弹窗开始退场（关闭按钮/超时/服务收起）：订阅方联动隐藏选区框。</summary>
    public event EventHandler? Dismissed;

    /// <summary>窗口已可见时被复用（新译文顶替）：取消进行中的退场动画并复播进场。</summary>
    public void ReplayEntry()
    {
        _autoHide.OnShown(IsMouseOver);
        PopupTransition.PlayEntry(RootBorder);
    }

    private void OnButtonPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _allowActivate = true;
    }

    private void OnRootBorderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not Button)
        {
            _allowActivate = true;
            if (_allowActivate)
            {
                Activate();
            }
        }
    }

    private void OnCopyButtonClick(object sender, RoutedEventArgs e)
    {
        _allowActivate = true;
        bool copied = false;
        try
        {
            if (_lastSelection != null && _lastTranslation != null)
            {
                string text = _lastSelection.Text + "\n" + _displayText;
                System.Windows.Clipboard.SetText(text);
                copied = true;
                _logger.LogInformation("Copied translation to clipboard");
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to copy translation to clipboard");
        }
        finally
        {
            _allowActivate = false;
        }

        if (copied)
        {
            ShowCopyFeedback();
        }
    }

    /// <summary>复制成功微反馈：详细模式按钮文字变「已复制 ✓」，简洁模式图标变绿色对勾，1.2 秒后还原，内容切换带 100ms 淡入。</summary>
    private void ShowCopyFeedback()
    {
        _copyFeedbackTimer?.Stop();

        PopupChrome.ApplyCopyFeedback(CopyButton, _detailed, true);
        PlayFeedbackFade(CopyButton);

        _copyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copyFeedbackTimer!.Stop();
            PopupChrome.ApplyCopyFeedback(CopyButton, _detailed, false);
            PlayFeedbackFade(CopyButton);
        };
        _copyFeedbackTimer.Start();
    }

    /// <summary>反馈内容切换的 100ms 淡入微动效（只动画按钮元素，不碰窗口 Opacity）。</summary>
    private static void PlayFeedbackFade(UIElement element)
    {
        var fade = new DoubleAnimation(0.4, 1.0, TimeSpan.FromMilliseconds(100))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        element.BeginAnimation(OpacityProperty, fade);
    }

    private void OnDismissButtonClick(object sender, RoutedEventArgs e)
    {
        _allowActivate = true;
        try
        {
            HideWithFade();
        }
        finally
        {
            _allowActivate = false;
        }
    }

    public void SetLastLayoutDipRect(DipRect rect)
    {
        LastLayoutDipRect = rect;
    }

    /// <summary>
    /// 配置朗读能力：开启朗读时显示"朗读"按钮，关闭或 TTS 不可用时隐藏。
    /// </summary>
    public void ApplyTextToSpeech(ITextToSpeechService? textToSpeech, bool enabled, string? targetLanguage)
    {
        _textToSpeech = textToSpeech;
        _speechLanguage = targetLanguage;
        SpeakButton.Visibility = enabled && textToSpeech != null ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 以当前窗口宽度对内容做无限高测量，返回真实所需内容高度（DIP）。
    /// 服务层用真实高度定位窗口，空间不足时由释义区滚动。
    /// </summary>
    public double MeasureDesiredContentHeight()
    {
        RootBorder.Measure(new System.Windows.Size(Width, double.PositiveInfinity));
        return RootBorder.DesiredSize.Height;
    }

    private void OnSpeakButtonClick(object sender, RoutedEventArgs e)
    {
        _allowActivate = true;
        try
        {
            // 优先朗读与展示一致的格式化译文，展示为空时退回原始译文/选中文本
            var text = !string.IsNullOrWhiteSpace(_displayText)
                ? _displayText
                : (_lastTranslation?.TargetText ?? WordHeader.Text);
            if (!string.IsNullOrWhiteSpace(text) && _textToSpeech != null)
            {
                _textToSpeech.Speak(text, _speechLanguage);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to speak translation");
        }
        finally
        {
            _allowActivate = false;
        }
    }
}

internal static class LoggingInteractionCoordinatorFactory
{
    private static readonly ILoggerFactory _factory = LoggerFactory.Create(b =>
    {
        b.AddDebug();
    });

    public static ILogger<T> CreateLogger<T>() => _factory.CreateLogger<T>();
}





