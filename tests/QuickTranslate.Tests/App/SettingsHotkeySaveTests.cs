using System.Reflection;
using System.Windows.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using QuickTranslate.App.Bootstrap;
using QuickTranslate.App.Coordination;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Platform.Hotkeys;
using QuickTranslate.Tests.Platform;
using Xunit;

namespace QuickTranslate.Tests.App;

public class SettingsHotkeySaveTests
{
    [Fact]
    public async Task TrayToggleWaitsForWindowSaveAndKeepsBothChanges()
    {
        var native = new FakeGlobalHotkeyService();
        var lifecycle = new FakeAppLifecycle();
        using var broker = new DefaultHotkeyBroker(native, lifecycle, NullLogger<DefaultHotkeyBroker>.Instance);
        var current = new AppSettings();
        var proposed = NewBindings();
        proposed.TargetLanguage = "ja";
        broker.RegisterDefaultsFromSettings(current);

        var manager = Substitute.For<ISettingsManager>();
        var trayWrite = new TaskCompletionSource<(string Language, bool DebugOverlay)>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SaveAsync(Arg.Any<AppSettings>()).Returns(call =>
        {
            var settings = call.Arg<AppSettings>();
            trayWrite.SetResult((settings.TargetLanguage, settings.DebugOverlayMode));
            return Task.CompletedTask;
        });
        using var services = new ServiceCollection()
            .AddSingleton(manager)
            .AddSingleton(Options.Create(current))
            .BuildServiceProvider();
        using var tray = new WinFormsTrayIconService(lifecycle, NullLogger<WinFormsTrayIconService>.Instance, services);
        using var item = new ToolStripMenuItem { Checked = true };
        var trayType = typeof(WinFormsTrayIconService);
        trayType.GetField("_debugModeMenuItem", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(tray, item);
        var menuReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        item.EnabledChanged += (_, _) =>
        {
            if (item.Enabled) menuReady.TrySetResult();
        };

        var pendingWindowWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var windowSave = SettingsSaveCoordinator.SaveWindowAsync(broker, current, proposed, _ => pendingWindowWrite.Task);
        try
        {
            trayType.GetMethod("OnDebugModeClick", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(tray, [item, EventArgs.Empty]);
            Assert.False(trayWrite.Task.IsCompleted);
            Assert.False(current.DebugOverlayMode);
        }
        finally
        {
            pendingWindowWrite.SetResult();
            await windowSave;
        }

        Assert.Equal(("ja", true), await trayWrite.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        await menuReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("ja", current.TargetLanguage);
        Assert.True(current.DebugOverlayMode);
        Assert.True(item.Checked);
    }

    [Fact]
    public async Task WindowSaveMergesTraySettingCommittedWhileItWasOpen()
    {
        var native = new FakeGlobalHotkeyService();
        using var broker = new DefaultHotkeyBroker(native, new FakeAppLifecycle(), NullLogger<DefaultHotkeyBroker>.Instance);
        var current = new AppSettings();
        var proposed = NewBindings();
        proposed.TargetLanguage = "ja";
        broker.RegisterDefaultsFromSettings(current);

        var manager = Substitute.For<ISettingsManager>();
        var pendingTrayWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SaveAsync(Arg.Any<AppSettings>()).Returns(pendingTrayWrite.Task);
        var traySave = SettingsSaveCoordinator.SaveDebugOverlayAsync(manager, current, enabled: true);

        bool? savedOverlay = null;
        var windowSave = SettingsSaveCoordinator.SaveWindowAsync(broker, current, proposed, settings =>
        {
            savedOverlay = settings.DebugOverlayMode;
            return Task.CompletedTask;
        });
        try
        {
            Assert.Null(savedOverlay);
            Assert.False(current.DebugOverlayMode);
        }
        finally
        {
            pendingTrayWrite.SetResult();
            await Task.WhenAll(traySave, windowSave).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(savedOverlay);
        Assert.True(current.DebugOverlayMode);
        Assert.Equal("ja", current.TargetLanguage);
    }

    [Fact]
    public async Task FailedTraySaveLeavesOverlayModeUnchanged()
    {
        var current = new AppSettings { DebugOverlayMode = true };
        var manager = Substitute.For<ISettingsManager>();
        manager.SaveAsync(Arg.Any<AppSettings>()).Returns(Task.FromException(new IOException("write failed")));

        await Assert.ThrowsAsync<IOException>(() => SettingsSaveCoordinator.SaveDebugOverlayAsync(manager, current, enabled: false));

        Assert.True(current.DebugOverlayMode);
    }

    private static AppSettings NewBindings() => new()
    {
        WordHotkey = new(HotkeyModifiers.Ctrl, KeyboardKey.D3),
        BlockHotkey = new(HotkeyModifiers.Ctrl, KeyboardKey.D4)
    };

    [Fact]
    public async Task ConflictAfterProbePreventsPersistenceAndPreservesOldBindings()
    {
        var native = new FakeGlobalHotkeyService();
        using var broker = new DefaultHotkeyBroker(native, new FakeAppLifecycle(), NullLogger<DefaultHotkeyBroker>.Instance);
        var old = new AppSettings();
        var next = NewBindings();
        broker.RegisterDefaultsFromSettings(old);
        Assert.True(broker.Probe(next.BlockHotkey.Modifiers, next.BlockHotkey.Key));
        native.RegisterFunc = (_, _, key) => key != KeyboardKey.D4;
        bool persisted = false;

        await Assert.ThrowsAsync<InvalidOperationException>(() => SettingsSaveCoordinator.SaveWindowAsync(broker, old, next, _ =>
        {
            persisted = true;
            return Task.CompletedTask;
        }));

        Assert.False(persisted);
        native.RegisterReturns = false;
        native.RegisterFunc = null;
        Assert.True(broker.Probe(old.WordHotkey.Modifiers, old.WordHotkey.Key));
        Assert.True(broker.Probe(old.BlockHotkey.Modifiers, old.BlockHotkey.Key));
        Assert.False(broker.Probe(next.WordHotkey.Modifiers, next.WordHotkey.Key));
    }

    [Fact]
    public async Task SecondSaveCannotReplaceBindingsWhileFirstSaveIsPending()
    {
        var native = new FakeGlobalHotkeyService();
        using var broker = new DefaultHotkeyBroker(native, new FakeAppLifecycle(), NullLogger<DefaultHotkeyBroker>.Instance);
        var old = new AppSettings();
        var next = NewBindings();
        broker.RegisterDefaultsFromSettings(old);
        var pendingWrite = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = SettingsSaveCoordinator.SaveWindowAsync(broker, old, next, _ => pendingWrite.Task);
        int registered = native.RegisterCalls.Count;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SettingsSaveCoordinator.SaveWindowAsync(broker, old, old, _ => Task.CompletedTask));
            Assert.Equal(registered, native.RegisterCalls.Count);
        }
        finally
        {
            pendingWrite.SetResult();
            await first;
        }
    }

    [Fact]
    public async Task PersistenceErrorRestoresBothOriginalBindings()
    {
        var native = new FakeGlobalHotkeyService();
        using var broker = new DefaultHotkeyBroker(native, new FakeAppLifecycle(), NullLogger<DefaultHotkeyBroker>.Instance);
        var old = new AppSettings();
        var next = NewBindings();
        broker.RegisterDefaultsFromSettings(old);
        var failure = new IOException("write failed");

        var thrown = await Assert.ThrowsAsync<IOException>(() => SettingsSaveCoordinator.SaveWindowAsync(broker, old, next, _ =>
        {
            Assert.Equal((DefaultHotkeyBroker.BlockId, HotkeyModifiers.Ctrl, KeyboardKey.D4), native.RegisterCalls[^1]);
            return Task.FromException(failure);
        }));

        Assert.Same(failure, thrown);
        Assert.Equal((DefaultHotkeyBroker.WordId, HotkeyModifiers.Alt, KeyboardKey.D1), native.RegisterCalls[^2]);
        Assert.Equal((DefaultHotkeyBroker.BlockId, HotkeyModifiers.Alt, KeyboardKey.D2), native.RegisterCalls[^1]);
    }
}
