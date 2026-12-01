using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Infrastructure.Logging;

namespace QuickTranslate.App.Coordination;

internal static class SettingsSaveCoordinator
{
    private static readonly SemaphoreSlim WindowSaveGate = new(1, 1);
    private static readonly SemaphoreSlim CommitGate = new(1, 1);

    internal static async Task SaveWindowAsync(IHotkeyBroker broker, AppSettings current,
        AppSettings proposed, Func<AppSettings, Task> persist)
    {
        // A window can reopen while its previous save is still writing.
        if (!WindowSaveGate.Wait(0)) throw new InvalidOperationException("设置正在保存，请稍后再试。");
        try
        {
            await CommitGate.WaitAsync();
            try
            {
                var oldWord = new HotkeyCombo(current.WordHotkey.Modifiers, current.WordHotkey.Key);
                var oldBlock = new HotkeyCombo(current.BlockHotkey.Modifiers, current.BlockHotkey.Key);
                var registration = broker.TryUpdateHotkeys(proposed.WordHotkey, proposed.BlockHotkey);
                if (!registration.IsSuccess)
                    throw new InvalidOperationException($"无法注册快捷键。{registration.ErrorMessage}");

                // The tray may have saved while the settings window was open.
                proposed.DebugOverlayMode = current.DebugOverlayMode;
                try
                {
                    await persist(proposed);
                }
                catch (Exception error)
                {
                    var rollback = broker.TryUpdateHotkeys(oldWord, oldBlock);
                    if (!rollback.IsSuccess)
                        throw new InvalidOperationException($"写入设置失败，原快捷键恢复失败。{rollback.ErrorMessage}", error);
                    throw;
                }

                current.ApplyFrom(proposed);
                LoggingSwitch.SetDebugEnabled(current.DebugLogging);
            }
            finally
            {
                CommitGate.Release();
            }
        }
        finally
        {
            WindowSaveGate.Release();
        }
    }

    internal static async Task SaveDebugOverlayAsync(ISettingsManager manager, AppSettings current, bool enabled)
    {
        await CommitGate.WaitAsync();
        try
        {
            var proposed = new AppSettings();
            proposed.ApplyFrom(current);
            proposed.DebugOverlayMode = enabled;
            await manager.SaveAsync(proposed);
            current.ApplyFrom(proposed);
        }
        finally
        {
            CommitGate.Release();
        }
    }
}
