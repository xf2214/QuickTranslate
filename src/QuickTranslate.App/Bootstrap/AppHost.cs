using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Coordination;
using QuickTranslate.App.Services;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Infrastructure;
using QuickTranslate.Platform;
using QuickTranslate.Platform.Automation;
using QuickTranslate.Platform.Hotkeys;
using QuickTranslate.TextToSpeech;

namespace QuickTranslate.App.Bootstrap;

public static class AppHost
{
    /// <summary>
    /// Compose the host. Host.Start loads settings before interaction services
    /// capture client configuration or create OCR work.
    /// </summary>
    public static IHost Build() => Build(null);

    internal static IHost Build(Action<IServiceCollection>? configure)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureServices((context, services) =>
            {
                services.AddInfrastructure(context.Configuration);
                services.AddPlatform();
                services.AddSingleton<ITrayIconService>(sp => new WinFormsTrayIconService(
                    sp.GetRequiredService<IAppLifecycle>(),
                    sp.GetRequiredService<ILogger<WinFormsTrayIconService>>(),
                    sp));
                services.AddSingleton<IHotkeyBroker, DefaultHotkeyBroker>();
                services.AddSingleton<InteractionSession>();
                services.AddSingleton<WordInteractionCoordinator>();
                services.AddSingleton<IInteractionCoordinator>(sp => sp.GetRequiredService<WordInteractionCoordinator>());
                services.AddSingleton<BlockInteractionCoordinator>();
                // 具体类型注册为主 + 接口映射到同一单例：StartupDisplayProbe 直接解析
                // WpfSelectionOverlayService（预热/拓扑清理），必须与 ISelectionOverlayService
                // 消费方拿到同一实例。历史 Bug：仅注册接口时 GetRequiredService<具体类> 抛
                // "No service for type ... has been registered"，启动即崩。
                services.AddSingleton<WpfSelectionOverlayService>();
                services.AddSingleton<ISelectionOverlayService>(sp => sp.GetRequiredService<WpfSelectionOverlayService>());
                services.AddSingleton<IWordPopupService, WpfWordPopupService>();
                services.AddSingleton<IBlockPopupService, WpfBlockPopupService>();
                services.AddSingleton<IStatusIndicatorService, WpfStatusIndicatorService>();
                services.AddSingleton<ISelectedTextProbe, UiAutomationSelectedTextProbe>();
                services.AddTextToSpeech();
                configure?.Invoke(services);
            })
            .Build();
    }

    internal static void PrepareInteraction(IServiceProvider services)
    {
        try
        {
            // 显示器探测/预热是优化与诊断层，失败不致命（物理定位本身不依赖预热）
            StartupDisplayProbe.Run(services);
        }
        catch (Exception ex)
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(AppHost)).LogWarning(
                ex, "StartupDisplayProbe failed on startup (non-fatal)");
        }
        WireBlockHotkey(services);
        WireWordHotkey(services);
    }

    /// <summary>
    /// 后台预热耗时组件：ONNX 会话（det/cls/rec）首次创建可达数百毫秒到秒级，
    /// 本地词典 packed 解析也要数十毫秒——若不预热，首次按热键的识别会吞下全部加载耗时。
    /// 预热失败不致命：真实管线首次识别时仍会惰性初始化。
    /// </summary>
    internal static void WarmUpInBackground(IServiceProvider services)
    {
        var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger("QuickTranslate.App.Bootstrap.AppHost");
        var stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        _ = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var ocr = services.GetRequiredService<IOcrEngine>();
                await ocr.WarmUpAsync(stopping).ConfigureAwait(false);
            }
            catch (Exception) when (stopping.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "OCR warm-up failed (non-fatal); first recognition will initialize lazily");
            }

            if (stopping.IsCancellationRequested)
                return;

            try
            {
                // 触发 Lazy 词典快照加载（packed 解析 + FrozenDictionary 构建）
                _ = services.GetRequiredService<ILocalDictionary>().Count;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Dictionary warm-up failed (non-fatal)");
            }

            logger.LogInformation("Warm-up finished in {Ms}ms", sw.ElapsedMilliseconds);
        }).ContinueWith(t =>
        {
            // 内层已 catch 业务异常；此处只兜 logger 本身抛出的极端情况，避免 UnobservedTaskException
            try { logger.LogError(t.Exception, "Warm-up background task faulted"); } catch { }
        }, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
    }

    private static void WireWordHotkey(IServiceProvider services)
    {
        // 历史根因：WordInteractionCoordinator 只被 DI 注册、从未在生产路径实例化，
        // 其构造函数订阅 broker.HotkeyFired(Word) 的副作用因此从未生效，导致 Alt+1 热键
        // 触发后没有任何订阅者 → “按了没反应 / 保存成功但热键不生效”。
        // 这里显式解析一次以强制构造，使 Word 协调器完成 HotkeyFired(Word) 订阅。
        var wordCoord = services.GetRequiredService<WordInteractionCoordinator>();
        var settings = services.GetRequiredService<IOptions<AppSettings>>().Value;
        var logger = services.GetRequiredService<ILogger<WordInteractionCoordinator>>();
        logger.LogDebug("WordInteractionCoordinator wired: {Hotkey} (Word) hotkey active",
            $"{settings.WordHotkey.Modifiers}+{settings.WordHotkey.Key}");
    }

    private static void WireBlockHotkey(IServiceProvider services)
    {
        var broker = services.GetRequiredService<IHotkeyBroker>();
        var blockCoord = services.GetRequiredService<BlockInteractionCoordinator>();
        var settings = services.GetRequiredService<IOptions<AppSettings>>().Value;
        var logger = services.GetRequiredService<ILogger<BlockInteractionCoordinator>>();

        services.GetRequiredService<WpfSelectionOverlayService>().MonitorDpiChanged += blockCoord.InvalidateRectangleMonitor;
        blockCoord.Start();

        broker.HotkeyFired += (sender, e) =>
        {
            if (e.Type == HotkeyEventType.Block)
            {
                logger.LogDebug("Block hotkey triggered");
                blockCoord.RunBlockPipeline();
            }
        };
    }
}
