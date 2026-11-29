using Microsoft.Extensions.DependencyInjection;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Platform.Tray;
using QuickTranslate.Platform.Win32;

namespace QuickTranslate.Platform;

public static class PlatformServiceCollectionExtensions
{
    public static IServiceCollection AddPlatform(this IServiceCollection services)
    {
        services.AddSingleton<GlobalHotkeyService>();
        services.AddSingleton<IGlobalHotkeyService>(sp => sp.GetRequiredService<GlobalHotkeyService>());
        services.AddSingleton<IPointerPressSource>(sp => sp.GetRequiredService<GlobalHotkeyService>());
        services.AddSingleton<ICursorService, CursorService>();
        services.AddSingleton<IMonitorService, MonitorService>();
        services.AddSingleton<IDpiMapper, DpiMapper>();
        services.AddSingleton<IScreenCapture, GdiScreenCapture>();

        services.AddSingleton<IAppLifecycle, DefaultAppLifecycle>();
        services.AddSingleton<IEscHook, DefaultEscHook>();

        services.AddSingleton<IStartupRegistrar, RegistryStartupRegistrar>();

        return services;
    }
}
