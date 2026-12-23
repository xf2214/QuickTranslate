using System.Net;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using QuickTranslate.App.Windows;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Common;
using QuickTranslate.Core.Options;
using QuickTranslate.Infrastructure.Logging;
using QuickTranslate.Infrastructure.Translation;
using Xunit;

namespace QuickTranslate.Tests.App;

public class SettingsWindowLayoutTests
{
    [Fact]
    public Task ModelPicker_UsesUnsavedValuesAndPreservesManualEdits() => RunOnSta(() =>
    {
        var manager = Substitute.For<ISettingsManager>();
        var broker = Substitute.For<IHotkeyBroker>();
        broker.Probe(Arg.Any<HotkeyModifiers>(), Arg.Any<KeyboardKey>()).Returns(true);
        broker.TryUpdateHotkeys(Arg.Any<HotkeyCombo>(), Arg.Any<HotkeyCombo>()).Returns(Result.Ok());
        var settings = new AppSettings { CustomLlmBaseUrl = "https://old.test/v1", CustomLlmModel = "manual",
            CustomLlmReasoningEffort = ReasoningEffort.None, PendingEndpointConfirmation = true };
        var handler = new ModelHandler();
        using var tester = new CustomOpenAiTranslationProvider(new HttpClient(handler), Options.Create(settings),
            NullLogger<CustomOpenAiTranslationProvider>.Instance);
        var window = new SettingsWindow(manager, broker, Substitute.For<IStartupRegistrar>(), Options.Create(settings),
            modelTester: tester) { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000 };
        try
        {
            window.Show();
            void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Pump();
            Assert.Null(window.FindName("QualityFast"));
            Assert.True(window.QualityBalanced.IsChecked);
            window.QualityBest.IsChecked = true;
            Assert.False(window.QualityBalanced.IsChecked);
            window.QualityBalanced.IsChecked = true;
            var model = window.CustomLlmModelBox;
            var editor = Assert.IsType<TextBox>(model.Template.FindName("PART_EditableTextBox", model));
            Assert.True(window.EndpointNotice.IsVisible);
            Assert.True(editor.IsVisible);
            Assert.Equal("manual", editor.Text);
            Assert.Equal("None", ((ComboBoxItem)window.ReasoningBox.SelectedItem).Tag);
            window.CustomLlmBaseUrlBox.Text = "https://new.test/v1";
            window.ApiKeyBox.Password = "test-credential";
            Assert.Equal("待保存", window.ApiKeyStatusText.Text);
            window.ClearApiKeyButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("待清除", window.ApiKeyStatusText.Text);
            window.ApiKeyBox.Password = "test-credential";
            window.FetchModelsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.Equal("https://new.test/v1/models", handler.Url);
            Assert.Equal("test-credential", handler.Auth);
            Assert.Equal("manual", editor.Text);
            Assert.Equal(2, model.Items.Count);
            model.IsDropDownOpen = true;
            Pump();
            model.SelectedIndex = 1;
            model.IsDropDownOpen = false;
            Assert.Equal("second", editor.Text);
            window.ReasoningBox.SelectedItem = window.ReasoningBox.Items.Cast<ComboBoxItem>()
                .Single(item => Equals(item.Tag, "Low"));
            Assert.Equal(Visibility.Collapsed, window.CustomLlmSendTemperatureCheckBox.Visibility);
            window.TestModelButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            using var body = JsonDocument.Parse(handler.Body!);
            Assert.Equal("second", body.RootElement.GetProperty("model").GetString());
            Assert.Equal("low", body.RootElement.GetProperty("reasoning_effort").GetString());
            Assert.False(body.RootElement.TryGetProperty("temperature", out _));
            Assert.Equal(ReasoningEffort.None, settings.CustomLlmReasoningEffort);
            window.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.Equal(ReasoningEffort.Low, settings.CustomLlmReasoningEffort);
            Assert.Equal("second", settings.CustomLlmModel);
            Assert.False(settings.PendingEndpointConfirmation);
            Assert.Equal(Visibility.Collapsed, window.EndpointNotice.Visibility);
            Assert.Equal(2, model.Items.Count);
            Assert.Equal("second", editor.Text);
            editor.Text = "manual-override";
            window.CustomLlmBaseUrlBox.Text = "https://other.test/v1";
            Assert.Empty(model.Items);
            Assert.Equal("manual-override", model.Text);
            Assert.Empty(window.ApiKeyBox.Password);
            window.CustomLlmRequireApiKeyCheckBox.IsChecked = false;
            Assert.False(window.ApiKeyBox.IsEnabled);
            Assert.Equal("未启用", window.ApiKeyStatusText.Text);
            handler.DelayList = true;
            window.FetchModelsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.FetchModelsButton.IsEnabled);
            window.CustomLlmBaseUrlBox.Text = "https://last.test/v1";
            Assert.True(handler.ListToken.IsCancellationRequested);
            handler.Release.SetResult();
            var deadline = DateTime.UtcNow.AddSeconds(3);
            while (!window.FetchModelsButton.IsEnabled && DateTime.UtcNow < deadline) Pump();
            Assert.True(window.FetchModelsButton.IsEnabled);
            Assert.Empty(model.Items);
            Assert.Equal("manual-override", model.Text);
        }
        finally { window.Close(); }
    });

    private sealed class ModelHandler : HttpMessageHandler
    {
        public string? Url { get; private set; }
        public string? Auth { get; private set; }
        public string? Body { get; private set; }
        public bool DelayList { get; set; }
        public CancellationToken ListToken { get; private set; }
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.AbsoluteUri;
            Auth = request.Headers.Authorization?.Parameter;
            if (DelayList)
            {
                ListToken = ct;
                await Release.Task.ConfigureAwait(false);
            }
            if (request.Content != null) Body = await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.Method == HttpMethod.Get
                    ? """{"data":[{"id":"first"},{"id":"second"}]}"""
                    : """{"choices":[{"message":{"content":"OK"}}]}""")
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task CancelledDebugLoggingEditDoesNotChangeRunTime(bool committed) => RunOnSta(() =>
    {
        var oldLevel = LoggingSwitch.IsDebugEnabled;
        var settings = new AppSettings { DebugLogging = committed };
        var manager = Substitute.For<ISettingsManager>();
        var window = new SettingsWindow(manager, Substitute.For<IHotkeyBroker>(),
            Substitute.For<IStartupRegistrar>(), Options.Create(settings));
        try
        {
            LoggingSwitch.SetDebugEnabled(committed);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            ((CheckBox)window.FindName("DebugLoggingBox")).IsChecked = !committed;
            ((Button)window.FindName("CancelButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.Equal(committed, settings.DebugLogging);
            Assert.Equal(committed, LoggingSwitch.IsDebugEnabled);
            _ = manager.DidNotReceiveWithAnyArgs().SaveAsync(default!);
        }
        finally
        {
            window.Close();
            LoggingSwitch.SetDebugEnabled(oldLevel);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DebugLoggingChangesOnlyOnSuccessfulSave(bool writeSucceeds) => RunOnSta(() =>
    {
        var oldLevel = LoggingSwitch.IsDebugEnabled;
        var settings = new AppSettings();
        var manager = Substitute.For<ISettingsManager>();
        var broker = Substitute.For<IHotkeyBroker>();
        broker.Probe(Arg.Any<HotkeyModifiers>(), Arg.Any<KeyboardKey>()).Returns(true);
        broker.TryUpdateHotkeys(Arg.Any<HotkeyCombo>(), Arg.Any<HotkeyCombo>()).Returns(Result.Ok());
        var window = new SettingsWindow(manager, broker, Substitute.For<IStartupRegistrar>(), Options.Create(settings));
        bool? editingWhileSaving = null;
        bool? debugWhileSaving = null;
        manager.SaveAsync(Arg.Is<AppSettings>(s => s.DebugLogging)).Returns(_ =>
        {
            editingWhileSaving = window.Sections.IsEnabled;
            debugWhileSaving = LoggingSwitch.IsDebugEnabled;
            return writeSucceeds ? Task.CompletedTask : Task.FromException(new System.IO.IOException("write failed"));
        });
        try
        {
            LoggingSwitch.SetDebugEnabled(false);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            ((CheckBox)window.FindName("DebugLoggingBox")).IsChecked = true;
            ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

            Assert.False(editingWhileSaving);
            Assert.True(window.Sections.IsEnabled);
            Assert.True(window.RestoreDefaultsButton.IsEnabled);
            Assert.False(debugWhileSaving);
            Assert.Equal(writeSucceeds, settings.DebugLogging);
            Assert.Equal(writeSucceeds, LoggingSwitch.IsDebugEnabled);
        }
        finally
        {
            window.Close();
            LoggingSwitch.SetDebugEnabled(oldLevel);
        }
    });

    [Fact]
    public Task LongStatusWrapsAndLeavesSaveOutsideScrollableContent() =>
        RunOnSta(() =>
        {
            var window = new SettingsWindow(Substitute.For<ISettingsManager>(), Substitute.For<IHotkeyBroker>(),
                Substitute.For<IStartupRegistrar>(), Options.Create(new AppSettings()));
            try { VerifyLayout(window); }
            finally { window.Close(); }
        });

    [Theory]
    [InlineData("", "", true)]
    [InlineData("https://example.org", "", false)]
    public Task SaveHandlesOfflineAndIncompleteConfiguration(string address, string model, bool shouldSave) =>
        RunOnSta(() =>
        {
            var manager = Substitute.For<ISettingsManager>();
            var broker = Substitute.For<IHotkeyBroker>();
            broker.Probe(Arg.Any<HotkeyModifiers>(), Arg.Any<KeyboardKey>()).Returns(true);
            broker.TryUpdateHotkeys(Arg.Any<HotkeyCombo>(), Arg.Any<HotkeyCombo>()).Returns(Result.Ok());
            var window = new SettingsWindow(manager, broker, Substitute.For<IStartupRegistrar>(), Options.Create(new AppSettings()));
            try
            {
                window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                ((TextBox)window.FindName("CustomLlmBaseUrlBox")).Text = address;
                ((ComboBox)window.FindName("CustomLlmModelBox")).Text = model;
                ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (shouldSave)
                    _ = manager.Received(1).SaveAsync(Arg.Is<AppSettings>(s => string.IsNullOrEmpty(s.CustomLlmBaseUrl)));
                else
                    _ = manager.DidNotReceiveWithAnyArgs().SaveAsync(default!);
                manager.DidNotReceiveWithAnyArgs().SetApiKey(default, default);
            }
            finally { window.Close(); }
        });

    [Fact]
    public Task FailedSettingsWriteRestoresKeyForTheSameEndpoint() => RunOnSta(() =>
    {
        const string endpoint = "https://example.org";
        var manager = Substitute.For<ISettingsManager>();
        var broker = Substitute.For<IHotkeyBroker>();
        broker.Probe(Arg.Any<HotkeyModifiers>(), Arg.Any<KeyboardKey>()).Returns(true);
        broker.TryUpdateHotkeys(Arg.Any<HotkeyCombo>(), Arg.Any<HotkeyCombo>()).Returns(Result.Ok());
        manager.GetApiKey(endpoint).Returns("old-test-value");
        manager.SaveAsync(Arg.Any<AppSettings>()).Returns(Task.FromException(new System.IO.IOException("write failed")));
        var window = new SettingsWindow(manager, broker, Substitute.For<IStartupRegistrar>(), Options.Create(new AppSettings()));
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            ((TextBox)window.FindName("CustomLlmBaseUrlBox")).Text = endpoint;
            ((ComboBox)window.FindName("CustomLlmModelBox")).Text = "test-model";
            ((CheckBox)window.FindName("CustomLlmRequireApiKeyCheckBox")).IsChecked = true;
            ((PasswordBox)window.FindName("ApiKeyBox")).Password = "new-test-value";
            ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Received.InOrder(() =>
            {
                manager.SetApiKey(endpoint, "new-test-value");
                manager.SetApiKey(endpoint, "old-test-value");
            });
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task CompactWindowCanNavigateAndRecoverFromValidationErrors() => RunOnSta(() =>
    {
        var broker = Substitute.For<IHotkeyBroker>();
        broker.Probe(Arg.Any<HotkeyModifiers>(), Arg.Any<KeyboardKey>()).Returns(true);
        var window = new SettingsWindow(Substitute.For<ISettingsManager>(), broker,
            Substitute.For<IStartupRegistrar>(), Options.Create(new AppSettings()))
            { ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual, Left = -10000 };
        try
        {
            window.Show();
            var auth = window.CustomLlmRequireApiKeyCheckBox;
            Assert.True(auth.IsChecked);
            var box = Assert.IsType<Border>(auth.Template.FindName("Box", auth));
            Assert.Same(window.FindResource("Brand600"), box.Background);
            var thumb = Assert.IsType<System.Windows.Shapes.Ellipse>(auth.Template.FindName("Thumb", auth));
            Assert.Equal(HorizontalAlignment.Right, thumb.HorizontalAlignment);
            auth.IsChecked = false;
            Assert.Equal(HorizontalAlignment.Left, thumb.HorizontalAlignment);
            auth.IsChecked = true;
            Assert.True(window.HideButton.TranslatePoint(new Point(), window).X > window.Navigation.TranslatePoint(new Point(), window).X);
            Assert.True(window.CloseButton.TranslatePoint(new Point(), window).X > window.ZoomButton.TranslatePoint(new Point(), window).X);
            var original = new Rect(window.Left, window.Top, window.Width, window.Height);
            window.ZoomButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(window.Height <= window.MaxHeight);
            window.ZoomButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(original, new Rect(window.Left, window.Top, window.Width, window.Height));
            window.HideButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(window.IsVisible);
            window.Show();
            window.FitWorkArea(900, 480);
            void Pump() => Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
            Pump();
            Assert.InRange(window.ActualHeight, 400, 480);
            window.CustomLlmBaseUrlBox.Text = "https://example.org";
            window.CacheLink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.Same(System.Windows.Media.Brushes.White, window.CacheLink.Background);
            Assert.True(window.ContentScroll.VerticalOffset > 0);
            Assert.True(window.CacheSection.TranslatePoint(new Point(), window).Y < window.SaveButton.TranslatePoint(new Point(), window).Y);
            window.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.True(window.ErrorBorder.IsVisible);
            var modelY = window.CustomLlmModelBox.TranslatePoint(new Point(), window).Y;
            Assert.InRange(modelY, window.ContentScroll.TranslatePoint(new Point(), window).Y,
                window.ErrorBorder.TranslatePoint(new Point(), window).Y - window.CustomLlmModelBox.ActualHeight);
            Assert.False(window.ToastBorder.IsHitTestVisible);
            Assert.True(window.SaveButton.TranslatePoint(new Point(), window).Y + window.SaveButton.ActualHeight <= window.ActualHeight);
        }
        finally { window.Close(); }
    });

    private static async Task RunOnSta(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                // Manually raised button events must resume on the same STA as real WPF input.
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                action();
                completion.SetResult();
            }
            catch (Exception exception)
            {
                completion.SetException(exception);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    private static void VerifyLayout(SettingsWindow window)
    {
        var root = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        var status = Assert.IsType<TextBlock>(window.FindName("HotkeyStatusText"));
        var version = Assert.IsType<TextBlock>(window.FindName("AppVersionText"));
        Assert.Equal("v" + typeof(SettingsWindow).Assembly.GetName().Version!.ToString(3), version.Text);
        var scroll = Assert.IsType<ScrollViewer>(window.FindName("ContentScroll"));
        var save = Assert.IsType<Button>(window.FindName("SaveButton"));
        var model = Assert.IsType<ComboBox>(window.FindName("CustomLlmModelBox"));
        status.Text = "单词: Ctrl+Alt+Shift+Win+PageDown  区域: Ctrl+Alt+Shift+Win+PageUp";

        var size = new Size(window.Width, window.Height);
        root.Measure(size);
        root.Arrange(new Rect(size));
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.DataBind);

        var statusBounds = status.TransformToAncestor(root).TransformBounds(new Rect(status.RenderSize));
        var versionPosition = version.TranslatePoint(new Point(), root);
        Assert.True(statusBounds.Height > status.FontSize * 2, "A long combination should wrap onto multiple lines.");
        Assert.True(statusBounds.Right < versionPosition.X, "The wrapped hotkeys should leave the version visible.");

        var scrollBounds = scroll.TransformToAncestor(root).TransformBounds(new Rect(scroll.RenderSize));
        var saveBounds = save.TransformToAncestor(root).TransformBounds(new Rect(save.RenderSize));
        Assert.True(saveBounds.Top >= scrollBounds.Bottom);
        Assert.True(saveBounds.Bottom <= size.Height);
        Assert.Same(window.FindName("CustomLlmModelLabel"), AutomationProperties.GetLabeledBy(model));
        Assert.True(model.IsEditable);
        Assert.True(model.ActualWidth > 140);
        Assert.True(((Button)window.FindName("FetchModelsButton")).ActualWidth > 50);
    }
}
