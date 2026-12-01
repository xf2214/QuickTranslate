using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Extensions.Options;
using NSubstitute;
using QuickTranslate.App.Windows;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Common;
using QuickTranslate.Core.Options;
using QuickTranslate.Infrastructure.Logging;
using Xunit;

namespace QuickTranslate.Tests.App;

public class SettingsWindowLayoutTests
{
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
        bool? debugWhileSaving = null;
        manager.SaveAsync(Arg.Is<AppSettings>(s => s.DebugLogging)).Returns(_ =>
        {
            debugWhileSaving = LoggingSwitch.IsDebugEnabled;
            return writeSucceeds ? Task.CompletedTask : Task.FromException(new System.IO.IOException("write failed"));
        });
        var window = new SettingsWindow(manager, broker, Substitute.For<IStartupRegistrar>(), Options.Create(settings));
        try
        {
            LoggingSwitch.SetDebugEnabled(false);
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            ((CheckBox)window.FindName("DebugLoggingBox")).IsChecked = true;
            ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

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
    [InlineData(false, "", "", true)]
    [InlineData(false, "https://example.org", "", false)]
    [InlineData(true, "https://example.org", "", true)]
    public Task SaveHandlesOfflineAndInactiveCustomConfiguration(bool qwen, string address, string model, bool shouldSave) =>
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
                ((TextBox)window.FindName("CustomLlmModelBox")).Text = model;
                if (qwen)
                {
                    var provider = (ComboBox)window.FindName("TranslationProviderBox");
                    provider.SelectedItem = provider.Items.Cast<ComboBoxItem>().Single(i => Equals(i.Tag, "QwenMt"));
                }
                ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                if (shouldSave)
                    _ = manager.Received(1).SaveAsync(Arg.Is<AppSettings>(s => string.IsNullOrEmpty(s.CustomLlmBaseUrl)
                        && s.TranslationProvider == (qwen ? TranslationProviderKind.QwenMt : TranslationProviderKind.CustomOpenAi)));
                else
                    _ = manager.DidNotReceiveWithAnyArgs().SaveAsync(default!);
                manager.DidNotReceiveWithAnyArgs().SetApiKey(default, default, default);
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
        manager.GetApiKey(TranslationProviderKind.CustomOpenAi, endpoint).Returns("old-test-value");
        manager.SaveAsync(Arg.Any<AppSettings>()).Returns(Task.FromException(new System.IO.IOException("write failed")));
        var window = new SettingsWindow(manager, broker, Substitute.For<IStartupRegistrar>(), Options.Create(new AppSettings()));
        try
        {
            window.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            ((TextBox)window.FindName("CustomLlmBaseUrlBox")).Text = endpoint;
            ((TextBox)window.FindName("CustomLlmModelBox")).Text = "test-model";
            ((CheckBox)window.FindName("CustomLlmRequireApiKeyCheckBox")).IsChecked = true;
            ((PasswordBox)window.FindName("ApiKeyBox")).Password = "new-test-value";
            ((Button)window.FindName("SaveButton")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Received.InOrder(() =>
            {
                manager.SetApiKey(TranslationProviderKind.CustomOpenAi, endpoint, "new-test-value");
                manager.SetApiKey(TranslationProviderKind.CustomOpenAi, endpoint, "old-test-value");
            });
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
        var provider = Assert.IsType<ComboBox>(window.FindName("TranslationProviderBox"));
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
        Assert.Same(window.FindName("TranslationProviderLabel"), AutomationProperties.GetLabeledBy(provider));
    }
}
