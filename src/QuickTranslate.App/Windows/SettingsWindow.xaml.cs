using System.Windows;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Animation;
using SWC = System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Coordination;
using QuickTranslate.App.Validation;
using QuickTranslate.App.Windows.Controls;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Cache;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Translation;
using WpfMessageBox = System.Windows.MessageBox;

namespace QuickTranslate.App.Windows;

public partial class SettingsWindow : Window
{
    private readonly ISettingsManager _settingsManager;
    private readonly IHotkeyBroker _hotkeyBroker;
    private readonly IStartupRegistrar _startupRegistrar;
    private readonly IOcrEngine? _ocrEngine;
    private readonly CustomOpenAiTranslationProvider? _modelTester;
    private IServiceScopeFactory? ModelTestScopes { get; init; }
    private readonly ICacheCleanupService? _cleanupService;
    private readonly IAppDataProvider? _appDataProvider;
    private readonly AppSettings _appSettings;
    private bool _apiKeyCleared;
    private string? _apiKeyEditorScope;
    private CancellationTokenSource? _listRequest;
    private CancellationTokenSource? _probeRequest;

    public SettingsWindow(
        ISettingsManager settingsManager,
        IHotkeyBroker hotkeyBroker,
        IStartupRegistrar startupRegistrar,
        IOptions<AppSettings> appSettingsOptions,
        IOcrEngine? ocrEngine = null,
        CustomOpenAiTranslationProvider? modelTester = null,
        ICacheCleanupService? cleanupService = null,
        IAppDataProvider? appDataProvider = null)
    {
        InitializeComponent();
        AppVersionText.Text = $"v{typeof(SettingsWindow).Assembly.GetName().Version!.ToString(3)}";

        _settingsManager = settingsManager;
        _hotkeyBroker = hotkeyBroker;
        _startupRegistrar = startupRegistrar;
        _ocrEngine = ocrEngine;
        _modelTester = modelTester;
        _cleanupService = cleanupService;
        _appDataProvider = appDataProvider;
        _appSettings = appSettingsOptions.Value;

        Loaded += OnLoaded;
        SourceInitialized += (_, _) => FitCurrentMonitor();
        DpiChanged += (_, _) => Dispatcher.InvokeAsync(FitCurrentMonitor);
        // 最小化时直接隐藏窗口（ShowInTaskbar=False 的最小化会缩成桌面左下角的三按钮小窗，体验差）
        StateChanged += OnWindowStateChanged;
        CancelButton.Click += (s, e) => Close();
        SaveButton.Click += OnSaveClicked;
        ClearApiKeyButton.Click += OnClearApiKeyClicked;
        CustomLlmBaseUrlBox.TextChanged += (_, _) => { InvalidateModels(); RefreshApiKeyEditor(); };
        ApiKeyBox.PasswordChanged += OnApiKeyEdited;
        CustomLlmRequireApiKeyCheckBox.Checked += (_, _) => { InvalidateModels(); UpdateApiKeyBadge(); };
        CustomLlmRequireApiKeyCheckBox.Unchecked += (_, _) => { InvalidateModels(); UpdateApiKeyBadge(); };
        FetchModelsButton.Click += OnFetchModelsClicked;
        CustomLlmModelBox.AddHandler(SWC.Primitives.TextBoxBase.TextChangedEvent,
            new SWC.TextChangedEventHandler((_, _) => InvalidateProbe()), true);
        ReasoningBox.SelectionChanged += (_, _) =>
        {
            bool allowTemperature = SelectedEffort is ReasoningEffort.Default or ReasoningEffort.None;
            CustomLlmSendTemperatureCheckBox.Visibility = allowTemperature ? Visibility.Visible : Visibility.Collapsed;
            TemperatureHint.Visibility = allowTemperature ? Visibility.Collapsed : Visibility.Visible;
            InvalidateProbe();
        };
        QualityBalanced.Checked += (_, _) => InvalidateProbe();
        QualityBest.Checked += (_, _) => InvalidateProbe();
        CustomLlmUseStreamingCheckBox.Click += (_, _) => InvalidateProbe();
        CustomLlmSendTemperatureCheckBox.Click += (_, _) => InvalidateProbe();
        Closed += (_, _) => { _listRequest?.Cancel(); _probeRequest?.Cancel(); };
        RestoreDefaultsButton.Click += OnRestoreDefaultsClicked;
        TestModelButton.Click += OnTestModelClicked;
        CleanCacheButton.Click += OnCleanCacheClicked;
        OpenAppDataButton.Click += OnOpenAppDataClicked;
        OpenLogDirButton.Click += OnOpenLogDirClicked;
    }

    public static SettingsWindow Create(IServiceProvider sp)
    {
        var settingsManager = sp.GetRequiredService<ISettingsManager>();
        var hotkeyBroker = sp.GetRequiredService<IHotkeyBroker>();
        var startupRegistrar = sp.GetRequiredService<IStartupRegistrar>();
        var appSettings = sp.GetRequiredService<IOptions<AppSettings>>();
        var ocrEngine = sp.GetService<IOcrEngine>();
        var cleanupService = sp.GetService<ICacheCleanupService>();
        var appDataProvider = sp.GetService<IAppDataProvider>();
        return new SettingsWindow(settingsManager, hotkeyBroker, startupRegistrar, appSettings, ocrEngine,
            cleanupService: cleanupService, appDataProvider: appDataProvider)
        {
            ModelTestScopes = sp.GetRequiredService<IServiceScopeFactory>()
        };
    }

    private void FitCurrentMonitor()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;
        var area = System.Windows.Forms.Screen.FromHandle(handle).WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        FitWorkArea(area.Width / dpi.DpiScaleX, area.Height / dpi.DpiScaleY);
    }

    internal void FitWorkArea(double width, double height)
    {
        const double margin = 24;
        MaxWidth = Math.Max(1, width - margin);
        MaxHeight = Math.Max(1, height - margin);
    }

    private Rect? _restoreBounds;
    private SWC.Button? _requestedLink;

    private void OnHideClicked(object sender, RoutedEventArgs e) => Hide();

    private void OnZoomClicked(object sender, RoutedEventArgs e)
    {
        if (_restoreBounds is { } bounds)
        {
            Left = bounds.Left;
            Top = bounds.Top;
            Width = bounds.Width;
            Height = bounds.Height;
            _restoreBounds = null;
            ZoomButton.Content = "\uE922";
            return;
        }

        FitCurrentMonitor();
        ZoomButton.Content = "\uE923";
        _restoreBounds = new Rect(Left, Top, Width, Height);
        var area = System.Windows.Forms.Screen.FromHandle(new System.Windows.Interop.WindowInteropHelper(this).Handle).WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        Width = Math.Min(900, MaxWidth);
        Height = MaxHeight;
        Left = (area.Left + area.Width / 2.0) / dpi.DpiScaleX - Width / 2;
        Top = (area.Top + area.Height / 2.0) / dpi.DpiScaleY - Height / 2;
    }

    private double SectionOffset(SWC.Button link) => link == ServiceLink ? 0 :
        ((FrameworkElement)FindName((string)link.Tag)).TranslatePoint(new System.Windows.Point(), Sections).Y;

    private void OnSectionClick(object sender, RoutedEventArgs e)
    {
        var link = (SWC.Button)sender;
        _requestedLink = link;
        ContentScroll.ScrollToVerticalOffset(SectionOffset(link));
        SelectLink(link);
    }

    private void OnContentScrolled(object sender, SWC.ScrollChangedEventArgs e)
    {
        if (e.OriginalSource != ContentScroll) return;
        // Several sections can share the last viewport. Keep the requested segment selected there.
        if (_requestedLink is { } requested &&
            Math.Abs(Math.Min(SectionOffset(requested), ContentScroll.ScrollableHeight) - e.VerticalOffset) < 1)
            return;

        _requestedLink = null;
        var active = ServiceLink;
        foreach (SWC.Button link in Navigation.Children)
            if (SectionOffset(link) <= e.VerticalOffset + 1) active = link;
        if (ContentScroll.ScrollableHeight > 0 && e.VerticalOffset >= ContentScroll.ScrollableHeight - 1)
            active = CacheLink;
        SelectLink(active);
    }

    private void SelectLink(SWC.Button active)
    {
        foreach (SWC.Button link in Navigation.Children)
            link.Background = link == active ? System.Windows.Media.Brushes.White : System.Windows.Media.Brushes.Transparent;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _ = RefreshCacheUsageAsync();

        SelectComboBoxItemByTag(ReasoningBox, _appSettings.CustomLlmReasoningEffort.ToString());
        CustomLlmBaseUrlBox.Text = _appSettings.CustomLlmBaseUrl ?? string.Empty;
        CustomLlmModelBox.Text = _appSettings.CustomLlmModel ?? string.Empty;
        CustomLlmRequireApiKeyCheckBox.IsChecked = _appSettings.CustomLlmRequireApiKey;
        CustomLlmUseStreamingCheckBox.IsChecked = _appSettings.CustomLlmUseStreaming;
        CustomLlmSendTemperatureCheckBox.IsChecked = _appSettings.CustomLlmSendTemperature;
        EndpointNotice.Visibility = _appSettings.PendingEndpointConfirmation ? Visibility.Visible : Visibility.Collapsed;

        ApiKeyBox.Password = string.Empty;
        _apiKeyCleared = false;
        RefreshApiKeyEditor();

        // 热键初始化
        var wordHotkey = new HotkeyCombo(_appSettings.WordHotkey.Modifiers, _appSettings.WordHotkey.Key);
        var blockHotkey = new HotkeyCombo(_appSettings.BlockHotkey.Modifiers, _appSettings.BlockHotkey.Key);

        WordHotkeyRecorder.Hotkey = wordHotkey;
        BlockHotkeyRecorder.Hotkey = blockHotkey;

        // 设置 Broker + OtherHotkey（用于实时自冲突探测）
        WordHotkeyRecorder.Broker = _hotkeyBroker;
        BlockHotkeyRecorder.Broker = _hotkeyBroker;
        WordHotkeyRecorder.OtherHotkey = blockHotkey;
        BlockHotkeyRecorder.OtherHotkey = wordHotkey;

        // 热键变化时联动更新 OtherHotkey
        WordHotkeyRecorder.HotkeyChangedByUser += (s, newVal) =>
        {
            BlockHotkeyRecorder.OtherHotkey = new HotkeyCombo(newVal.Modifiers, newVal.Key);
            UpdateHotkeyStatusPreview();
        };
        BlockHotkeyRecorder.HotkeyChangedByUser += (s, newVal) =>
        {
            WordHotkeyRecorder.OtherHotkey = new HotkeyCombo(newVal.Modifiers, newVal.Key);
            UpdateHotkeyStatusPreview();
        };

        // 翻译偏好
        SelectComboBoxItemByTag(TargetLanguageBox, _appSettings.TargetLanguage);
        SetQualityRadio(_appSettings.TranslationQuality);

        // 行为设置
        StartOnBootBox.IsChecked = _startupRegistrar.IsEnabled;
        CloseOutsideBox.IsChecked = _appSettings.CloseOnOutsideClick;
        DebugLoggingBox.IsChecked = _appSettings.DebugLogging;
        EnableReadAloudBox.IsChecked = _appSettings.EnableTextToSpeech;
        HardwareAccelerationCheckBox.IsChecked = _appSettings.UseHardwareAcceleration;
        DisableSystemProxyCheckBox.IsChecked = _appSettings.DisableSystemProxy;
        EnableDragSelectionBox.IsChecked = _appSettings.EnableDragSelection;
        var displayStyle = string.IsNullOrWhiteSpace(_appSettings.PopupDisplayStyle) ? "detailed" : _appSettings.PopupDisplayStyle;
        SelectComboBoxItemByTag(PopupDisplayStyleBox, displayStyle);

        // 系统状态
        RefreshSystemStatus();

        HideError();
        HideToast();

        // macOS 式入场：淡入 + 轻微上浮
        var sb = new Storyboard();
        var fade = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(220)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(fade, this);
        Storyboard.SetTargetProperty(fade, new PropertyPath(OpacityProperty));
        sb.Children.Add(fade);
        sb.Begin();
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
        // Win+D / 其他途径触发最小化时同样直接隐藏，避免出现左下角小窗
        if (WindowState == WindowState.Minimized)
        {
            Hide();
        }
    }

    private void OnTitleBarDragMove(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void UpdateHotkeyStatusPreview()
    {
        var w = HotkeyRecorder.FormatHotkey(WordHotkeyRecorder.Hotkey.Modifiers, WordHotkeyRecorder.Hotkey.Key);
        var b = HotkeyRecorder.FormatHotkey(BlockHotkeyRecorder.Hotkey.Modifiers, BlockHotkeyRecorder.Hotkey.Key);
        HotkeyStatusText.Text = $"单词: {w}  区域: {b}";
    }

    private void SetQualityRadio(TranslationQuality q)
    {
        if (q == TranslationQuality.Best) QualityBest.IsChecked = true;
        else QualityBalanced.IsChecked = true;
    }

    private TranslationQuality GetQualityFromRadio() =>
        QualityBest.IsChecked == true ? TranslationQuality.Best : TranslationQuality.Balanced;

    private static void SelectComboBoxItemByTag(SWC.ComboBox combo, string? tag)
    {
        if (tag == null) return;
        foreach (var item in combo.Items)
        {
            if (item is SWC.ComboBoxItem cbi && string.Equals(cbi.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = cbi;
                return;
            }
        }
    }

    private bool _hasSavedKey;

    private void UpdateApiKeyBadge()
    {
        using var password = ApiKeyBox.SecurePassword;
        var (label, color, background) = _apiKeyCleared ? ("待清除", "Warning", "WarningBg")
            : CustomLlmRequireApiKeyCheckBox.IsChecked != true ? ("未启用", "TextSecondary", "BgAccent")
            : password.Length > 0 ? ("待保存", "Brand600", "Brand50")
            : _hasSavedKey ? ("已配置", "Success", "SuccessBg") : ("未填", "Warning", "WarningBg");
        ApiKeyStatusText.Text = label;
        ApiKeyStatusText.Foreground = (System.Windows.Media.Brush)FindResource(color);
        ApiKeyStatusBadge.Background = (System.Windows.Media.Brush)FindResource(background);
    }

    private void RefreshSystemStatus()
    {
        // OCR 引擎状态
        if (_ocrEngine != null)
        {
            OcrEngineName.Text = _ocrEngine.EngineName;
            if (_ocrEngine.IsAvailable)
            {
                OcrEngineBadge.Background = (System.Windows.Media.Brush)FindResource("SuccessBg");
                OcrEngineStatus.Text = "可用";
                OcrEngineStatus.Foreground = (System.Windows.Media.Brush)FindResource("Success");
            }
            else
            {
                OcrEngineBadge.Background = (System.Windows.Media.Brush)FindResource("DangerBg");
                OcrEngineStatus.Text = "不可用";
                OcrEngineStatus.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
            }
        }
        else
        {
            OcrEngineName.Text = "未注册";
            OcrEngineBadge.Background = (System.Windows.Media.Brush)FindResource("WarningBg");
            OcrEngineStatus.Text = "未知";
            OcrEngineStatus.Foreground = (System.Windows.Media.Brush)FindResource("Warning");
        }

        // 热键注册状态（从 Broker 探测）
        UpdateHotkeyStatusPreview();

    }

    private void OnApiKeyEdited(object sender, RoutedEventArgs e)
    {
        _apiKeyCleared = false;
        InvalidateModels();
        UpdateApiKeyBadge();
    }

    private void OnClearApiKeyClicked(object sender, RoutedEventArgs e)
    {
        ApiKeyBox.Password = string.Empty;
        _apiKeyCleared = true;
        InvalidateModels();
        UpdateApiKeyBadge();
    }

    private void RefreshApiKeyEditor()
    {
        if (!IsLoaded) return;
        string? endpoint = null;
        try { endpoint = ChatCompletionsEndpoint.ForRequest(CustomLlmBaseUrlBox.Text, authenticated: true).AbsoluteUri; }
        catch (TranslationException) { /* Partial addresses do not have a saved key. */ }

        if (_apiKeyEditorScope != endpoint)
        {
            _apiKeyEditorScope = endpoint;
            _apiKeyCleared = false;
            ApiKeyBox.Password = string.Empty;
        }
        _hasSavedKey = endpoint != null && _settingsManager.GetApiKey(endpoint) is not null;
        UpdateApiKeyBadge();
    }

    private void OnRestoreDefaultsClicked(object sender, RoutedEventArgs e)
    {
        var result = WpfMessageBox.Show(
            this,
            "确定要恢复所有默认设置吗？\n（热键将重置为 Alt+1 / Alt+2，翻译偏好和选项也将恢复默认）",
            "恢复默认设置",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);

        if (result != MessageBoxResult.OK)
            return;

        var defaults = new AppSettings();
        var defWord = new HotkeyCombo(defaults.WordHotkey.Modifiers, defaults.WordHotkey.Key);
        var defBlock = new HotkeyCombo(defaults.BlockHotkey.Modifiers, defaults.BlockHotkey.Key);

        WordHotkeyRecorder.Hotkey = defWord;
        BlockHotkeyRecorder.Hotkey = defBlock;
        WordHotkeyRecorder.OtherHotkey = defBlock;
        BlockHotkeyRecorder.OtherHotkey = defWord;

        SelectComboBoxItemByTag(TargetLanguageBox, defaults.TargetLanguage);
        SelectComboBoxItemByTag(ReasoningBox, defaults.CustomLlmReasoningEffort.ToString());
        CustomLlmBaseUrlBox.Text = defaults.CustomLlmBaseUrl;
        CustomLlmModelBox.Text = defaults.CustomLlmModel;
        CustomLlmRequireApiKeyCheckBox.IsChecked = defaults.CustomLlmRequireApiKey;
        CustomLlmUseStreamingCheckBox.IsChecked = defaults.CustomLlmUseStreaming;
        CustomLlmSendTemperatureCheckBox.IsChecked = defaults.CustomLlmSendTemperature;
        InvalidateModels();
        SetQualityRadio(defaults.TranslationQuality);
        StartOnBootBox.IsChecked = defaults.StartWithWindows;
        CloseOutsideBox.IsChecked = defaults.CloseOnOutsideClick;
        DebugLoggingBox.IsChecked = defaults.DebugLogging;
        EnableReadAloudBox.IsChecked = defaults.EnableTextToSpeech;
        HardwareAccelerationCheckBox.IsChecked = defaults.UseHardwareAcceleration;
        DisableSystemProxyCheckBox.IsChecked = defaults.DisableSystemProxy;
        EnableDragSelectionBox.IsChecked = defaults.EnableDragSelection;
        SelectComboBoxItemByTag(PopupDisplayStyleBox, defaults.PopupDisplayStyle);

        UpdateHotkeyStatusPreview();
        ShowError("");
        ShowToast("已恢复默认设置，记得点击「保存设置」使其生效。");
    }

    private void ShowError(string msg)
    {
        if (string.IsNullOrEmpty(msg))
        {
            HideError();
            return;
        }
        HideToast();
        ErrorLabel.Text = msg;
        ErrorBorder.Visibility = Visibility.Visible;
    }

    private void HideError()
    {
        ErrorLabel.Text = string.Empty;
        ErrorBorder.Visibility = Visibility.Collapsed;
    }

    private void ShowToast(string msg)
    {
        ToastText.Text = msg;
        ToastBorder.Opacity = 0;
        ToastBorder.Visibility = Visibility.Visible;

        var sb = new Storyboard();
        var daIn = new DoubleAnimation(0, 1, new Duration(TimeSpan.FromMilliseconds(200)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Storyboard.SetTarget(daIn, ToastBorder);
        Storyboard.SetTargetProperty(daIn, new PropertyPath(OpacityProperty));
        sb.Children.Add(daIn);

        // 3秒后淡出
        var daOut = new DoubleAnimation(1, 0, new Duration(TimeSpan.FromMilliseconds(300)))
        {
            BeginTime = TimeSpan.FromSeconds(3),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        Storyboard.SetTarget(daOut, ToastBorder);
        Storyboard.SetTargetProperty(daOut, new PropertyPath(OpacityProperty));
        sb.Children.Add(daOut);

        sb.Completed += (s, _) =>
        {
            if (ToastBorder.Opacity <= 0.01)
                ToastBorder.Visibility = Visibility.Collapsed;
        };
        sb.Begin();
    }

    private void HideToast()
    {
        ToastBorder.Visibility = Visibility.Collapsed;
        ToastBorder.Opacity = 0;
    }

    private async void OnSaveClicked(object sender, RoutedEventArgs e)
    {
        if (!SaveButton.IsEnabled) return;
        HideError();

        var wordHotkey = WordHotkeyRecorder.Hotkey;
        var blockHotkey = BlockHotkeyRecorder.Hotkey;
        bool oldHardware = _appSettings.UseHardwareAcceleration;
        bool newHardware = HardwareAccelerationCheckBox.IsChecked == true;
        bool hardwareChanged = oldHardware != newHardware;
        bool oldProxy = _appSettings.DisableSystemProxy;
        bool newProxy = DisableSystemProxyCheckBox.IsChecked == true;
        bool proxyChanged = oldProxy != newProxy;

        var validation = SettingsValidator.Validate(wordHotkey, blockHotkey, _hotkeyBroker);
        if (!validation.IsSuccess)
        {
            ShowError(validation.ErrorMessage ?? "验证失败");
            HotkeySection.BringIntoView();
            return;
        }

        var endpoint = CustomLlmBaseUrlBox.Text.Trim();
        var model = CustomLlmModelBox.Text.Trim();
        var customLlmValidation = SettingsValidator.ValidateCustomLlm(endpoint, model, allowEmpty: true);
        if (!customLlmValidation.IsSuccess)
        {
            ShowError(customLlmValidation.ErrorMessage ?? "自定义大模型配置无效");
            FrameworkElement field = endpoint.Length > 0 && model.Length == 0 ? CustomLlmModelBox : CustomLlmBaseUrlBox;
            field.BringIntoView();
            field.Focus();
            return;
        }

        SaveButton.IsEnabled = Sections.IsEnabled = RestoreDefaultsButton.IsEnabled = false;
        SaveButton.Content = "保存中…";
        try
        {
            bool requiresKey = CustomLlmRequireApiKeyCheckBox.IsChecked == true;
            var typedKey = requiresKey ? ChatCompletionsEndpoint.NormalizeApiKey(ApiKeyBox.Password) : string.Empty;
            if (endpoint.Length != 0 || typedKey.Length != 0)
                _ = ChatCompletionsEndpoint.ForRequest(endpoint, authenticated: requiresKey);

            var targetLangItem = TargetLanguageBox.SelectedItem as SWC.ComboBoxItem;
            var displayStyleItem = PopupDisplayStyleBox.SelectedItem as SWC.ComboBoxItem;
            var displayStyle = displayStyleItem?.Tag?.ToString() ?? "detailed";
            if (displayStyle != "compact" && displayStyle != "detailed") displayStyle = "detailed";

            var newSettings = new AppSettings
            {
                WordHotkey = new HotkeyCombo(wordHotkey.Modifiers, wordHotkey.Key),
                BlockHotkey = new HotkeyCombo(blockHotkey.Modifiers, blockHotkey.Key),
                TargetLanguage = targetLangItem?.Tag?.ToString() ?? _appSettings.TargetLanguage,
                TranslationQuality = GetQualityFromRadio(),
                StartWithWindows = StartOnBootBox.IsChecked == true,
                CloseOnOutsideClick = CloseOutsideBox.IsChecked == true,
                DebugLogging = DebugLoggingBox.IsChecked == true,
                EnableTextToSpeech = EnableReadAloudBox.IsChecked == true,
                EnableSelectedTextProbe = _appSettings.EnableSelectedTextProbe,
                EnableDragSelection = EnableDragSelectionBox.IsChecked == true,
                UseHardwareAcceleration = newHardware,
                DisableSystemProxy = newProxy,
                CustomLlmReasoningEffort = SelectedEffort,
                CustomLlmBaseUrl = endpoint,
                CustomLlmModel = model,
                CustomLlmRequireApiKey = CustomLlmRequireApiKeyCheckBox.IsChecked == true,
                CustomLlmUseStreaming = CustomLlmUseStreamingCheckBox.IsChecked == true,
                CustomLlmSendTemperature = CustomLlmSendTemperatureCheckBox.IsChecked == true,
                CustomLlmMaxContextLines = _appSettings.CustomLlmMaxContextLines,
                PopupDisplayStyle = displayStyle
            };

            bool replaceKey = requiresKey && typedKey.Length != 0;
            bool changeKey = replaceKey || _apiKeyCleared;
            await SettingsSaveCoordinator.SaveWindowAsync(_hotkeyBroker, _appSettings, newSettings,
                settings => PersistSettingsAsync(settings, changeKey, replaceKey ? typedKey : null));

            if (newSettings.StartWithWindows)
                _startupRegistrar.Enable();
            else
                _startupRegistrar.Disable();

            // 更新其他 HotkeyRecorder 的 OtherHotkey（指向新保存的）
            WordHotkeyRecorder.OtherHotkey = new HotkeyCombo(newSettings.BlockHotkey.Modifiers, newSettings.BlockHotkey.Key);
            BlockHotkeyRecorder.OtherHotkey = new HotkeyCombo(newSettings.WordHotkey.Modifiers, newSettings.WordHotkey.Key);

            // 更新 API Key 徽章、系统状态
            _apiKeyCleared = false;
            // Clearing the editor after persisting the same key must not discard the fetched list.
            ApiKeyBox.PasswordChanged -= OnApiKeyEdited;
            try { ApiKeyBox.Clear(); }
            finally { ApiKeyBox.PasswordChanged += OnApiKeyEdited; }
            EndpointNotice.Visibility = Visibility.Collapsed;
            RefreshApiKeyEditor();
            RefreshSystemStatus();

            // 核显加速状态变化：尝试重建 OCR Session，下一次 OCR 生效；失败则提示重启生效
            string proxySuffix = proxyChanged ? " 代理设置已更新，重启应用后生效。" : "";
            string baseToast = "✔ 保存成功！设置已生效，可关闭窗口。" + proxySuffix;
            if (hardwareChanged)
            {
                string hwToastSuffix = " 核显设置将在重启后生效。";
                if (_ocrEngine is QuickTranslate.Infrastructure.Ocr.PaddleOcrV6Engine paddle)
                {
                    try
                    {
                        await paddle.RebuildSessionsIfNeededAsync().ConfigureAwait(true);
                        hwToastSuffix = !newHardware
                            ? " 核显加速已关闭，OCR 使用 CPU。"
                            : paddle.ActiveExecutionProvider == "DML"
                                ? " 块模式的 DirectML 加速已就绪。"
                                : " DirectML 初始化失败，块模式使用 CPU。";
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"RebuildSessionsIfNeededAsync failed: {ex.Message}");
                        hwToastSuffix = " OCR 暂未应用新的核显设置，请重启应用。";
                    }
                }
                baseToast += hwToastSuffix;
            }

            // Toast 提示，不立即关闭窗口
            ShowToast(baseToast);
        }
        catch (Exception ex)
        {
            ShowError($"保存失败：{ex.Message}");
        }
        finally
        {
            SaveButton.Content = "保存设置";
            SaveButton.IsEnabled = Sections.IsEnabled = RestoreDefaultsButton.IsEnabled = true;
        }
    }

    private async Task PersistSettingsAsync(AppSettings settings, bool changeKey, string? newKey)
    {
        var endpoint = settings.CustomLlmBaseUrl;
        var previousKey = changeKey ? _settingsManager.GetApiKey(endpoint) : null;
        if (changeKey) _settingsManager.SetApiKey(endpoint, newKey);
        try
        {
            await _settingsManager.SaveAsync(settings);
        }
        catch (Exception saveError) when (changeKey)
        {
            try { _settingsManager.SetApiKey(endpoint, previousKey); }
            catch (Exception restoreError)
            {
                throw new InvalidOperationException("设置写入失败，原 API Key 未能恢复，请重新配置。",
                    new AggregateException(saveError, restoreError));
            }
            throw;
        }
    }

    private ReasoningEffort SelectedEffort =>
        Enum.TryParse<ReasoningEffort>((ReasoningBox.SelectedItem as SWC.ComboBoxItem)?.Tag?.ToString(), out var effort)
            ? effort : ReasoningEffort.Default;

    private void InvalidateProbe()
    {
        _probeRequest?.Cancel();
        SetModelTestStatus("用当前设置发送一次测试请求，验证模型是否可用。", "");
    }

    private void InvalidateModels()
    {
        _listRequest?.Cancel();
        InvalidateProbe();
        SetModels(null);
        ModelListStatus.Text = "可手动输入模型 ID，或获取列表后选择。";
    }

    private void SetModels(IReadOnlyList<string>? models)
    {
        // Changing ItemsSource can clear a selected model, including a manually entered ID.
        var current = CustomLlmModelBox.Text;
        CustomLlmModelBox.IsDropDownOpen = false;
        CustomLlmModelBox.ItemsSource = models;
        CustomLlmModelBox.Text = current;
    }

    private async void OnFetchModelsClicked(object sender, RoutedEventArgs e)
    {
        using var cts = new CancellationTokenSource();
        _listRequest = cts;
        FetchModelsButton.IsEnabled = false;
        ModelListStatus.Text = "正在获取模型…";
        try
        {
            using var scope = ModelTestScopes?.CreateScope();
            var provider = _modelTester ?? scope?.ServiceProvider.GetRequiredService<CustomOpenAiTranslationProvider>();
            if (provider == null)
            {
                ModelListStatus.Text = "模型服务不可用，可手动输入模型 ID。";
                return;
            }
            var url = CustomLlmBaseUrlBox.Text.Trim();
            var models = await provider.ListModelsAsync(url, ResolveApiKeyForTest(url),
                CustomLlmRequireApiKeyCheckBox.IsChecked == true, cts.Token);
            if (cts.IsCancellationRequested) return;
            SetModels(models);
            ModelListStatus.Text = models.Count == 0 ? "没有可选模型，可手动输入模型 ID。"
                : $"已获取 {models.Count} 个模型，请选择支持对话的模型并测试连接。";
            if (models.Count > 0 && IsActive && !CustomLlmModelBox.IsKeyboardFocusWithin)
                CustomLlmModelBox.IsDropDownOpen = true;
        }
        catch (TranslationException ex)
        {
            if (cts.IsCancellationRequested) return;
            ModelListStatus.Text = ex.ErrorCode switch
            {
                TranslationErrorCode.ConfigurationRequired => ex.Message,
                TranslationErrorCode.AuthFailed => "无权获取模型，请检查 API Key 或手动输入模型 ID。",
                TranslationErrorCode.Throttled => "请求过于频繁，请稍后重试。",
                TranslationErrorCode.Timeout => "获取模型超时，请检查网络后重试。",
                TranslationErrorCode.NetworkUnavailable => "无法连接服务，请检查 API 地址和网络。",
                _ => "无法读取 /models 列表，可手动输入模型 ID。"
            };
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!cts.IsCancellationRequested) ModelListStatus.Text = "获取模型失败，可手动输入模型 ID。";
        }
        finally
        {
            _listRequest = null;
            FetchModelsButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 测试优先使用当前输入；已保存的密钥仅能用于同一服务和端点。
    /// </summary>
    private string ResolveApiKeyForTest(string endpoint)
    {
        if (CustomLlmRequireApiKeyCheckBox.IsChecked != true) return string.Empty;
        var typedKey = ChatCompletionsEndpoint.NormalizeApiKey(ApiKeyBox.Password);
        if (typedKey.Length != 0) return typedKey;
        return _apiKeyCleared ? string.Empty : _settingsManager.GetApiKey(endpoint) ?? string.Empty;
    }

    private void SetModelTestStatus(string text, string state)
    {
        ModelTestStatus.Text = text;
        ModelTestStatus.Foreground = state switch
        {
            "ok" => (System.Windows.Media.Brush)FindResource("Success"),
            "fail" => (System.Windows.Media.Brush)FindResource("Danger"),
            "testing" => (System.Windows.Media.Brush)FindResource("Warning"),
            _ => (System.Windows.Media.Brush)FindResource("TextSecondary")
        };
    }

    private async void OnTestModelClicked(object sender, RoutedEventArgs e)
    {
        var baseUrl = CustomLlmBaseUrlBox.Text.Trim();
        var model = CustomLlmModelBox.Text.Trim();
        var apiKey = ResolveApiKeyForTest(baseUrl);

        using var cts = new CancellationTokenSource();
        _probeRequest = cts;
        TestModelButton.IsEnabled = false;
        SetModelTestStatus("正在测试…", "testing");

        try
        {
            using var scope = ModelTestScopes?.CreateScope();
            var tester = _modelTester ?? scope?.ServiceProvider.GetService<CustomOpenAiTranslationProvider>();
            if (tester == null)
            {
                SetModelTestStatus("测试组件不可用", "fail");
                return;
            }
            var options = _appSettings.CaptureTranslationSettings() with
            {
                Quality = GetQualityFromRadio(),
                RequireApiKey = CustomLlmRequireApiKeyCheckBox.IsChecked == true,
                UseStreaming = CustomLlmUseStreamingCheckBox.IsChecked == true,
                SendTemperature = CustomLlmSendTemperatureCheckBox.IsChecked == true,
                ReasoningEffort = SelectedEffort
            };
            var result = await tester.TestConnectionAsync(baseUrl, model, apiKey, options, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (result.Success)
            {
                SetModelTestStatus($"✔ 模型可用（延迟 {(int)result.Latency!.Value.TotalMilliseconds} ms）", "ok");
            }
            else
            {
                SetModelTestStatus("✖ " + result.Message, "fail");
            }
        }
        catch (Exception)
        {
            if (!cts.IsCancellationRequested) SetModelTestStatus("✖ 测试失败，请检查服务配置", "fail");
        }
        finally
        {
            _probeRequest = null;
            TestModelButton.IsEnabled = true;
        }
    }

    private async Task RefreshCacheUsageAsync()
    {
        if (_cleanupService == null)
        {
            CacheUsageText.Text = "清理服务未就绪";
            return;
        }

        try
        {
            CacheUsageText.Text = "正在计算缓存占用...";
            var summary = await _cleanupService.GetStorageSummaryAsync();
            double mb = summary.TotalDiskBytes / (1024.0 * 1024.0);
            string sizeStr = mb >= 0.1 ? $"{mb:F1} MB" : $"{summary.TotalDiskBytes / 1024.0:F0} KB";
            CacheUsageText.Text = $"当前已占用空间：约 {sizeStr}";
            CacheUsageDetailText.Text = $"翻译缓存 {summary.L2RowCount} 条 · 历史日志 {summary.LogFileCount} 个 · 临时文件 {(summary.TempFileSizeBytes / 1024.0):F0} KB";
        }
        catch
        {
            CacheUsageText.Text = "缓存占用计算失败";
        }
    }

    private async void OnCleanCacheClicked(object sender, RoutedEventArgs e)
    {
        if (_cleanupService == null) return;

        CleanCacheButton.IsEnabled = false;
        CleanCacheButton.Content = "清理中...";
        CleanResultFeedbackText.Visibility = Visibility.Collapsed;

        try
        {
            var result = await _cleanupService.CleanupAsync();
            double freedMb = result.FreedBytes / (1024.0 * 1024.0);
            string freedStr = freedMb >= 0.1 ? $"{freedMb:F1} MB" : $"{result.FreedBytes / 1024.0:F0} KB";

            CleanResultFeedbackText.Text = result.L2Cleared
                ? $"✓ 清理完成，已释放 {freedStr} 空间"
                : $"已释放 {freedStr} 空间。翻译缓存未能清理。";
            CleanResultFeedbackText.Foreground = (System.Windows.Media.Brush)FindResource(result.L2Cleared ? "Success" : "Danger");
            CleanResultFeedbackText.Visibility = Visibility.Visible;

            await RefreshCacheUsageAsync();
        }
        catch (Exception ex)
        {
            CleanResultFeedbackText.Text = "清理失败：" + ex.Message;
            CleanResultFeedbackText.Foreground = (System.Windows.Media.Brush)FindResource("Danger");
            CleanResultFeedbackText.Visibility = Visibility.Visible;
        }
        finally
        {
            CleanCacheButton.IsEnabled = true;
            CleanCacheButton.Content = "立即清理";
        }
    }

    private void OnOpenAppDataClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _appDataProvider?.GetAppDataDirectory()
                       ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickTranslate");
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    private void OnOpenLogDirClicked(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = _appDataProvider?.GetLogDirectory()
                       ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QuickTranslate", "Logs");
            if (Directory.Exists(path))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }
}
