using Microsoft.Extensions.Logging.Abstractions;
using QuickTranslate.App.Windows;
using QuickTranslate.Core.Options;
using QuickTranslate.Platform.Hotkeys;
using QuickTranslate.Tests.Platform;
using Xunit;

namespace QuickTranslate.Tests.App;

public class SettingsHotkeySaveTests
{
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

        await Assert.ThrowsAsync<InvalidOperationException>(() => SettingsWindow.SaveWithHotkeysAsync(broker, old, next, () =>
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
        var first = SettingsWindow.SaveWithHotkeysAsync(broker, old, next, () => pendingWrite.Task);
        int registered = native.RegisterCalls.Count;
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SettingsWindow.SaveWithHotkeysAsync(broker, old, old, () => Task.CompletedTask));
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

        var thrown = await Assert.ThrowsAsync<IOException>(() => SettingsWindow.SaveWithHotkeysAsync(broker, old, next, () =>
        {
            Assert.Equal((DefaultHotkeyBroker.BlockId, HotkeyModifiers.Ctrl, KeyboardKey.D4), native.RegisterCalls[^1]);
            return Task.FromException(failure);
        }));

        Assert.Same(failure, thrown);
        Assert.Equal((DefaultHotkeyBroker.WordId, HotkeyModifiers.Alt, KeyboardKey.D1), native.RegisterCalls[^2]);
        Assert.Equal((DefaultHotkeyBroker.BlockId, HotkeyModifiers.Alt, KeyboardKey.D2), native.RegisterCalls[^1]);
    }
}
