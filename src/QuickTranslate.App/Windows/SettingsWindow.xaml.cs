using System.Windows;
using System.Diagnostics;
using System.IO;
using System.Windows.Input;
using System.Windows.Media.Animation;
using SWC = System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Validation;
using QuickTranslate.App.Windows.Controls;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Cache;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Logging;
using QuickTranslate.Infrastructure.Translation;
using WpfMessageBox = System.Windows.MessageBox;

namespace QuickTranslate.App.Windows;

public partial class SettingsWindow : Window
{
    private static readonly SemaphoreSlim SaveGate = new(1, 1);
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
    private (TranslationProviderKind Provider, string? Endpoint) _apiKeyEditorScope;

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
        // 最小化时直接隐藏窗口（ShowInTaskbar=False 的最小化会缩成桌面左下角的三按钮小窗，体验差）
        StateChanged += OnWindowStateChanged;
        CancelButton.Click += (s, e) => Close();
        SaveButton.Click += OnSaveClicked;
        ClearApiKeyButton.Click += OnClearApiKeyClicked;
        CustomLlmBaseUrlBox.TextChanged += (_, _) => RefreshApiKeyEditor();
        RestoreDefaultsButton.Click += OnRestoreDefaultsClicked;
        TestModelButton.Click += OnTestModelClicked;
        CleanCacheButton.Click += OnCleanCacheClicked;
        OpenAppDataButton.Click += OnOpenAppDataClicked;
        OpenLogDirButton.Click += OnOpenLogDirClicked;
        DebugLoggingBox.Checked += (s, e) => LoggingSwitch.SetDebugEnabled(true);
        DebugLoggingBox.Unchecked += (s, e) => LoggingSwitch.SetDebugEnabled(false);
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

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _ = RefreshCacheUsageAsync();

        // 翻译引擎 + 自定义大模型
        SelectComboBoxItemByTag(TranslationProviderBox, _appSettings.TranslationProvider.ToString());
        CustomLlmBaseUrlBox.Text = _appSettings.CustomLlmBaseUrl ?? string.Empty;
        CustomLlmModelBox.Text = _appSettings.CustomLlmModel ?? string.Empty;
        CustomLlmRequireApiKeyCheckBox.IsChecked = _appSettings.CustomLlmRequireApiKey;
        CustomLlmUseStreamingCheckBox.IsChecked = _appSettings.CustomLlmUseStreaming;
        CustomLlmSendTemperatureCheckBox.IsChecked = _appSettings.CustomLlmSendTemperature;
        UpdateCustomLlmPanelVisibility();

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
        switch (q)
        {
            case TranslationQuality.Fast:
                QualityFast.IsChecked = true;
                break;
            case TranslationQuality.Balanced:
                QualityBalanced.IsChecked = true;
                break;
            case TranslationQuality.Best:
                QualityBest.IsChecked = true;
                break;
        }
    }

    private TranslationQuality GetQualityFromRadio()
    {
        if (QualityBest.IsChecked == true) return TranslationQuality.Best;
        if (QualityBalanced.IsChecked == true) return TranslationQuality.Balanced;
        return TranslationQuality.Fast;
    }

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

    private void UpdateApiKeyBadge(bool configured)
    {
        if (configured)
        {
            ApiKeyStatusBadge.Background = (System.Windows.Media.Brush)FindResource("SuccessBg");
            ApiKeyStatusText.Text = "已配置";
            ApiKeyStatusText.Foreground = (System.Windows.Media.Brush)FindResource("Success");
        }
        else
        {
            ApiKeyStatusBadge.Background = (System.Windows.Media.Brush)FindResource("WarningBg");
            ApiKeyStatusText.Text = "未填";
            ApiKeyStatusText.Foreground = (System.Windows.Media.Brush)FindResource("Warning");
        }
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

    private void OnClearApiKeyClicked(object sender, RoutedEventArgs e)
    {
        ApiKeyBox.Password = string.Empty;
        _apiKeyCleared = true;
        UpdateApiKeyBadge(false);
    }

    private void OnTranslationProviderChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // ComboBox 在 InitializeComponent/初始SelectedItem 绑定阶段就会触发；此时面板可能尚未就绪
        if (CustomLlmPanel != null)
        {
            UpdateCustomLlmPanelVisibility();
        }
        RefreshApiKeyEditor();
    }

    private void RefreshApiKeyEditor()
    {
        if (!IsLoaded) return;
        var provider = GetProviderKindFromCombo();
        string? endpoint = null;
        if (provider == TranslationProviderKind.CustomOpenAi)
        {
            try { endpoint = ChatCompletionsEndpoint.ForRequest(CustomLlmBaseUrlBox.Text, authenticated: true).AbsoluteUri; }
            catch (TranslationException) { }
        }

        if (_apiKeyEditorScope != (provider, endpoint))
        {
            _apiKeyEditorScope = (provider, endpoint);
            _apiKeyCleared = false;
            ApiKeyBox.Password = string.Empty;
        }
        UpdateApiKeyBadge(!_apiKeyCleared && _settingsManager.GetApiKey(provider, endpoint) is not null);
    }

    private void UpdateCustomLlmPanelVisibility()
    {
        var item = TranslationProviderBox.SelectedItem as SWC.ComboBoxItem;
        var tag = item?.Tag?.ToString();
        CustomLlmPanel.Visibility = tag == "QwenMt"
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private TranslationProviderKind GetProviderKindFromCombo()
    {
        var item = TranslationProviderBox.SelectedItem as SWC.ComboBoxItem;
        return item?.Tag?.ToString() == "QwenMt"
            ? TranslationProviderKind.QwenMt
            : TranslationProviderKind.CustomOpenAi;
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
        SelectComboBoxItemByTag(TranslationProviderBox, defaults.TranslationProvider.ToString());
        CustomLlmBaseUrlBox.Text = defaults.CustomLlmBaseUrl;
        CustomLlmModelBox.Text = defaults.CustomLlmModel;
        CustomLlmRequireApiKeyCheckBox.IsChecked = defaults.CustomLlmRequireApiKey;
        CustomLlmUseStreamingCheckBox.IsChecked = defaults.CustomLlmUseStreaming;
        CustomLlmSendTemperatureCheckBox.IsChecked = defaults.CustomLlmSendTemperature;
        UpdateCustomLlmPanelVisibility();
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
            return;
        }

        var providerKind = GetProviderKindFromCombo();
        var endpoint = CustomLlmBaseUrlBox.Text.Trim();
        var model = CustomLlmModelBox.Text.Trim();
        var customLlmValidation = SettingsValidator.ValidateCustomLlm(endpoint, model, allowEmpty: true);
        if (!customLlmValidation.IsSuccess)
        {
            if (providerKind == TranslationProviderKind.CustomOpenAi)
            {
                ShowError(customLlmValidation.ErrorMessage ?? "自定义大模型配置无效");
                return;
            }
            // Switching away can leave a half-edited field on the hidden panel.
            endpoint = _appSettings.CustomLlmBaseUrl ?? string.Empty;
            model = _appSettings.CustomLlmModel ?? string.Empty;
        }

        SaveButton.IsEnabled = false;
        try
        {
            bool requiresKey = providerKind == TranslationProviderKind.QwenMt || CustomLlmRequireApiKeyCheckBox.IsChecked == true;
            var typedKey = ChatCompletionsEndpoint.NormalizeApiKey(ApiKeyBox.Password);
            if (providerKind == TranslationProviderKind.CustomOpenAi && (endpoint.Length != 0 || typedKey.Length != 0))
                _ = ChatCompletionsEndpoint.ForRequest(endpoint, authenticated: requiresKey);

            bool debugEnabled = DebugLoggingBox.IsChecked == true;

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
                DebugLogging = debugEnabled,
                // 调试模式由托盘菜单控制，保存设置时保留当前值
                DebugOverlayMode = _appSettings.DebugOverlayMode,
                EnableTextToSpeech = EnableReadAloudBox.IsChecked == true,
                EnableSelectedTextProbe = _appSettings.EnableSelectedTextProbe,
                EnableDragSelection = EnableDragSelectionBox.IsChecked == true,
                UseHardwareAcceleration = newHardware,
                DisableSystemProxy = newProxy,
                TranslationProvider = providerKind,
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
            await SaveWithHotkeysAsync(_hotkeyBroker, _appSettings, newSettings,
                () => PersistSettingsAsync(newSettings, changeKey, replaceKey ? typedKey : null));

            if (newSettings.StartWithWindows)
                _startupRegistrar.Enable();
            else
                _startupRegistrar.Disable();
            LoggingSwitch.SetDebugEnabled(debugEnabled);

            // 更新其他 HotkeyRecorder 的 OtherHotkey（指向新保存的）
            WordHotkeyRecorder.OtherHotkey = new HotkeyCombo(newSettings.BlockHotkey.Modifiers, newSettings.BlockHotkey.Key);
            BlockHotkeyRecorder.OtherHotkey = new HotkeyCombo(newSettings.WordHotkey.Modifiers, newSettings.WordHotkey.Key);

            // 更新 API Key 徽章、系统状态
            _apiKeyCleared = false;
            ApiKeyBox.Password = string.Empty;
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
            SaveButton.IsEnabled = true;
        }
    }

    private async Task PersistSettingsAsync(AppSettings settings, bool changeKey, string? newKey)
    {
        var provider = settings.TranslationProvider;
        var endpoint = settings.CustomLlmBaseUrl;
        var previousKey = changeKey ? _settingsManager.GetApiKey(provider, endpoint) : null;
        if (changeKey) _settingsManager.SetApiKey(provider, endpoint, newKey);
        try
        {
            await _settingsManager.SaveAsync(settings);
        }
        catch (Exception saveError) when (changeKey)
        {
            try { _settingsManager.SetApiKey(provider, endpoint, previousKey); }
            catch (Exception restoreError)
            {
                throw new InvalidOperationException("设置写入失败，原 API Key 未能恢复，请重新配置。",
                    new AggregateException(saveError, restoreError));
            }
            throw;
        }
    }

    internal static async Task SaveWithHotkeysAsync(IHotkeyBroker broker, AppSettings current,
        AppSettings proposed, Func<Task> persist)
    {
        // A window can close and reopen while its previous save is still writing.
        if (!SaveGate.Wait(0)) throw new InvalidOperationException("设置正在保存，请稍后再试。");
        try
        {
            var oldWord = new HotkeyCombo(current.WordHotkey.Modifiers, current.WordHotkey.Key);
            var oldBlock = new HotkeyCombo(current.BlockHotkey.Modifiers, current.BlockHotkey.Key);
            var registration = broker.TryUpdateHotkeys(proposed.WordHotkey, proposed.BlockHotkey);
            if (!registration.IsSuccess)
                throw new InvalidOperationException($"无法注册快捷键。{registration.ErrorMessage}");

            try
            {
                await persist();
            }
            catch (Exception error)
            {
                var rollback = broker.TryUpdateHotkeys(oldWord, oldBlock);
                if (!rollback.IsSuccess)
                    throw new InvalidOperationException($"写入设置失败，原快捷键恢复失败。{rollback.ErrorMessage}", error);
                throw;
            }
            current.ApplyFrom(proposed);
        }
        finally
        {
            SaveGate.Release();
        }
    }

    // ===== 模型连通性测试 =====

    /// <summary>
    /// 测试优先使用当前输入；已保存的密钥仅能用于同一服务和端点。
    /// </summary>
    private string ResolveApiKeyForTest(string endpoint)
    {
        if (CustomLlmRequireApiKeyCheckBox.IsChecked != true) return string.Empty;
        var typedKey = ChatCompletionsEndpoint.NormalizeApiKey(ApiKeyBox.Password);
        if (typedKey.Length != 0) return typedKey;
        return _apiKeyCleared ? string.Empty : _settingsManager.GetApiKey(TranslationProviderKind.CustomOpenAi, endpoint) ?? string.Empty;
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
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(40));
            var result = await tester.TestConnectionAsync(baseUrl, model, apiKey,
                CustomLlmRequireApiKeyCheckBox.IsChecked == true,
                CustomLlmUseStreamingCheckBox.IsChecked == true,
                CustomLlmSendTemperatureCheckBox.IsChecked == true, cts.Token);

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
            SetModelTestStatus("✖ 测试失败，请检查服务配置", "fail");
        }
        finally
        {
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
