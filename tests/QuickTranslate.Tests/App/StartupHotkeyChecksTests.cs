using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Bootstrap;
using QuickTranslate.App.ViewModels;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Platform.Hotkeys;
using QuickTranslate.Tests.Platform;
using Xunit;

namespace QuickTranslate.Tests.App;

public class StartupHotkeyChecksTests
{
    [Fact]
    public void StartupCheckShowsAnOccupiedBlockBindingAsUnavailable()
    {
        var native = new FakeGlobalHotkeyService
        {
            RegisterFunc = (id, _, _) => id != DefaultHotkeyBroker.BlockId
        };
        using var broker = new DefaultHotkeyBroker(native, new FakeAppLifecycle(), NullLogger<DefaultHotkeyBroker>.Instance);
        var settings = new AppSettings();
        broker.RegisterDefaultsFromSettings(settings);
        using var services = new ServiceCollection()
            .AddSingleton(Options.Create(settings))
            .AddSingleton<IHotkeyBroker>(broker)
            .BuildServiceProvider();

        var (status, detail) = StartupSplashCoordinator.ProbeHotkeys(services);

        Assert.Equal(StartupCheckStatus.Warning, status);
        Assert.Contains("Alt+1 已注册", detail, StringComparison.Ordinal);
        Assert.Contains("Alt+2 未注册", detail, StringComparison.Ordinal);
        Assert.Contains("托盘设置", detail, StringComparison.Ordinal);

        var newBlock = new HotkeyCombo(HotkeyModifiers.Ctrl, KeyboardKey.D2);
        native.RegisterFunc = (_, mods, _) => mods == HotkeyModifiers.Ctrl;
        Assert.True(broker.TryUpdateHotkeys(settings.WordHotkey, newBlock).IsSuccess);

        (status, detail) = StartupSplashCoordinator.ProbeHotkeys(services);

        Assert.Equal(StartupCheckStatus.Success, status);
        Assert.Contains("Alt+1 已注册", detail, StringComparison.Ordinal);
        Assert.Contains("Ctrl+2 已注册", detail, StringComparison.Ordinal);
        Assert.DoesNotContain("Alt+2", detail, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupCheckWarnsWhenNativeRegistrationStatusIsUnavailable()
    {
        using var services = new ServiceCollection().BuildServiceProvider();

        var (status, detail) = StartupSplashCoordinator.ProbeHotkeys(services);

        Assert.Equal(StartupCheckStatus.Warning, status);
        Assert.Contains("托盘设置", detail, StringComparison.Ordinal);
    }
}
