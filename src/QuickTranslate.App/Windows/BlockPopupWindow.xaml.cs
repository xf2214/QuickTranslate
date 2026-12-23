using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Translation;
using QuickTranslate.Platform.Win32;
using QuickTranslate.TextToSpeech;

namespace QuickTranslate.App.Windows;

public partial class BlockPopupWindow : Window, IFadeOutHideable, IPhysicalPlacementAware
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
    private bool _interactive;
    private ITextToSpeechService? _textToSpeech;
    private string? _speechLanguage;
    private DispatcherTimer? _copyFeedbackTimer;
    private readonly PopupAutoHideController _autoHide;

    // StringBuilder 累积流式译文：避免 FullText += delta 的 O(n²) 拷贝
    private readonly StringBuilder _fullText = new();
    private readonly DispatcherTimer _streamTimer;
    private const int StreamFrameMs = 24;

    public string FullText => _fullText.ToString();

    // 保存 ResetContent 传入的原始源文，供粘性重算时估算宽度（格式化后的 preview 已丢失换行等信息）
    private string? _sourcePreviewText;

    public string? CurrentSourceText => _sourcePreviewText;

    // 显示模式与流式状态
    private bool _isDetailed = true;
    private bool _isStreaming = true;
    private bool _isError;
    private bool _resettingSource;

    // 流式追加后通知宿主可按需重算弹窗尺寸；由 WpfBlockPopupService 节流处理
    public event EventHandler? ContentGrew;
    public event EventHandler? SourceExpansionChanged;

    internal bool IsDetailed => _isDetailed;
    internal string DisplayText { get; private set; } = string.Empty;

    public BlockPopupWindow()
    {
        InitializeComponent();
        _streamTimer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(StreamFrameMs)
        };
        _streamTimer.Tick += (_, _) => FlushStream();
        Closed += (_, _) => _streamTimer.Stop();

        CopyButton.Click += OnCopyButtonClick;
        DismissButton.Click += OnDismissButtonClick;
        SpeakButton.Click += OnSpeakButtonClick;
        RootBorder.PreviewMouseDown += OnRootBorderPreviewMouseDown;

        SourceToggle.Checked += OnSourceExpansionChanged;
        SourceToggle.Unchecked += OnSourceExpansionChanged;
        SizeChanged += (_, e) => UpdateSourceScrollLimit(e.NewSize.Height);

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

        // 默认详细模式（若未通过 ApplyDisplayMode 指定则为详细）
        ApplyDisplayMode(true);
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
        WindowStyleHelper.ApplyNoActivate(hwnd);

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

    private void OnRootBorderPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_interactive)
        {
            _interactive = true;
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            WindowStyleHelper.SetForegroundWindow(hwnd);
        }
    }

    public void ApplyDisplayMode(bool detailed)
    {
        _isDetailed = detailed;
        if (IsLoaded)
        {
            UpdateSourceScrollLimit(ActualHeight);
        }
        UpdateSourceSection();
        RenderTranslation();
        PopupChrome.ApplyFooterMode(SpeakButton, CopyButton, detailed);
        _copyFeedbackTimer?.Stop();
        PopupChrome.ApplyCopyFeedback(CopyButton, detailed, false);
    }

    private void UpdateSourceSection()
    {
        var hasSource = !string.IsNullOrWhiteSpace(SourceText.Text);
        SourceSection.Visibility = hasSource ? Visibility.Visible : Visibility.Collapsed;
        SourcePreview.Visibility = hasSource && _isDetailed && !IsSourceExpanded
            ? Visibility.Visible
            : Visibility.Collapsed;
        SourceScroll.Visibility = hasSource && IsSourceExpanded ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSourceScrollLimit(double windowHeight)
    {
        // 工作区限高时为译文保留至少一行，并让页脚保持可操作。
        double reservedHeight = _isDetailed ? 184 : 154;
        SourceScroll.MaxHeight = Math.Clamp(windowHeight - reservedHeight, 0, 120);
    }


    internal bool IsSourceExpanded => SourceToggle.IsChecked == true;

    internal void ToggleSourceExpansion() => SourceToggle.IsChecked = !IsSourceExpanded;

    private void OnSourceExpansionChanged(object sender, RoutedEventArgs e)
    {
        UpdateSourceSection();
        // 收起时窗口会同步缩小。先让 Auto 行重新测量原文框，避免沿用展开高度挤掉译文。
        SourceSection.InvalidateMeasure();
        if (!_resettingSource)
        {
            SourceExpansionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void AppendChunk(string delta, bool followScroll = true)
    {
        _fullText.Append(delta);
        _isStreaming = true;
        _isError = false;
        if (followScroll && DisplayText.Length > 0)
        {
            if (!_streamTimer.IsEnabled) _streamTimer.Start();
            return;
        }
        FlushStream(followScroll);
    }

    private void FlushStream(bool followScroll = true)
    {
        _streamTimer.Stop();
        bool follow = followScroll && TranslationScroll.ScrollableHeight - TranslationScroll.VerticalOffset <= 24;
        DisplayText = TranslationDisplayFormatter.ForBlock(FullText);
        RenderTranslation();
        if (follow)
        {
            TranslationScroll.ScrollToEnd();
        }
        ContentGrew?.Invoke(this, EventArgs.Empty);
    }

    private void RenderTranslation()
    {
        bool hasTranslation = !_isError && DisplayText.Length > 0;
        bool isWaiting = _isStreaming && !hasTranslation;
        HeaderRow.Visibility = _isDetailed ? Visibility.Visible : Visibility.Collapsed;
        StreamingBadge.Visibility = _isDetailed && _isStreaming && hasTranslation
            ? Visibility.Visible
            : Visibility.Collapsed;
        CopyButton.IsEnabled = hasTranslation;
        SpeakButton.IsEnabled = hasTranslation;
        TranslationText.Foreground = _isError
            ? PopupChrome.DangerRed
            : isWaiting ? PopupChrome.SecondaryText : PopupChrome.PrimaryText;
        TranslationText.Inlines.Clear();
        if (!_isDetailed && _isStreaming && hasTranslation)
        {
            TranslationText.Inlines.Add(new Run(DisplayText));
            TranslationText.Inlines.Add(new Run(PopupChrome.StreamingCursor) { Foreground = PopupChrome.AccentBlue });
        }
        else
        {
            TranslationText.Text = isWaiting ? "正在翻译…" : DisplayText;
        }
    }

    public void MarkStreamCompleted()
    {
        if (!_isStreaming)
        {
            return;
        }

        _isStreaming = false;
        _autoHide.SetSuspended(false);
        if (_streamTimer.IsEnabled)
        {
            FlushStream();
            return;
        }
        RenderTranslation();
        ContentGrew?.Invoke(this, EventArgs.Empty);
    }

    public void ResetContent(string? sourceText = null)
    {
        _streamTimer.Stop();
        _interactive = false;
        _sourcePreviewText = sourceText;
        _fullText.Clear();
        DisplayText = string.Empty;
        _isStreaming = true;
        _autoHide.SetSuspended(true);
        _isError = false;
        _copyFeedbackTimer?.Stop();
        PopupChrome.ApplyCopyFeedback(CopyButton, _isDetailed, false);

        SourceText.Text = TranslationDisplayFormatter.ForSourcePreview(sourceText);
        SourcePreview.Text = SourceText.Text;
        UpdateHeader(0);
        _resettingSource = true;
        SourceToggle.IsChecked = false;
        _resettingSource = false;
        UpdateSourceSection();
        TranslationScroll.ScrollToTop();
        SourceScroll.ScrollToTop();
        RenderTranslation();
    }

    public void UpdateHeader(int lineCount)
    {
        SourceLineCount.Text = lineCount > 0 ? $"{lineCount} 行" : string.Empty;
        SourceLineCount.Visibility = lineCount > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void ShowError(string shortMessage)
    {
        _streamTimer.Stop();
        _fullText.Clear();
        DisplayText = shortMessage;
        _isStreaming = false;
        _autoHide.SetSuspended(false);
        _isError = true;
        TranslationScroll.ScrollToTop();
        RenderTranslation();
    }

    /// <summary>带淡出退场的隐藏（自动隐藏/服务收起链路统一入口）。</summary>
    public void HideWithFade()
    {
        _streamTimer.Stop();
        if (!IsVisible)
            return;

        // 同 Word 弹窗：退场即通知，选区不等自动隐藏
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

    private void OnCopyButtonClick(object sender, RoutedEventArgs e)
    {
        if (_streamTimer.IsEnabled) FlushStream();
        bool copied = false;
        try
        {
            // WHY：WYSIWYG 复制——展示层格式化后的译文为准，避免原始 markdown 残留
            if (!_isError && DisplayText.Length > 0)
            {
                System.Windows.Clipboard.SetText(DisplayText);
                copied = true;
            }
        }
        catch
        {
        }

        if (copied)
        {
            ShowCopyFeedback();
        }
    }

    /// <summary>复制成功微反馈：通过 PopupChrome 按模式切换（详细文字/简洁绿勾）1.2 秒后还原，内容切换带 100ms 淡入。</summary>
    private void ShowCopyFeedback()
    {
        _copyFeedbackTimer?.Stop();

        bool detailed = _isDetailed;
        PopupChrome.ApplyCopyFeedback(CopyButton, detailed, true);
        PlayFeedbackFade(CopyButton);

        _copyFeedbackTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        _copyFeedbackTimer.Tick += (_, _) =>
        {
            _copyFeedbackTimer!.Stop();
            PopupChrome.ApplyCopyFeedback(CopyButton, detailed, false);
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
        HideWithFade();
    }

    public PhysicalSize GetPreferredPhysicalSize(uint dpiX, uint dpiY)
    {
        int w = (int)Math.Round(340.0 * dpiX / 96.0);
        int h = (int)Math.Round(360.0 * dpiY / 96.0);
        return new PhysicalSize(w, h);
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

    private void OnSpeakButtonClick(object sender, RoutedEventArgs e)
    {
        if (_streamTimer.IsEnabled) FlushStream();
        try
        {
            if (!_isError && DisplayText.Length > 0 && _textToSpeech != null)
            {
                _textToSpeech.Speak(DisplayText, _speechLanguage);
            }
        }
        catch
        {
        }
    }
}




