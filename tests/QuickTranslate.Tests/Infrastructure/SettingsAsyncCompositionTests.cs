using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using QuickTranslate.App.Bootstrap;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Persistence;
using QuickTranslate.Infrastructure.Ocr;
using QuickTranslate.Infrastructure.Translation;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure;

/// <summary>
/// Validates the async DI composition fix:
/// - no sync-over-async in ServiceCollectionExtensions factories,
/// - SettingsManager is registered once as concrete and forwarded,
/// - settings are guaranteed loaded before first consumer use via HostedService.
/// </summary>
public class SettingsAsyncCompositionTests : IDisposable
{
    private readonly string _tmpDir;
    private readonly string _logDir;

    public SettingsAsyncCompositionTests()
    {
        _tmpDir = Path.Combine(Path.GetTempPath(), $"qt_async_comp_{Guid.NewGuid():N}");
        _logDir = Path.Combine(_tmpDir, "logs");
        Directory.CreateDirectory(_tmpDir);
        Directory.CreateDirectory(_logDir);
        Environment.SetEnvironmentVariable("QUICKTRANSLATE_APPDATA", _tmpDir);
        Environment.SetEnvironmentVariable("QUICKTRANSLATE_LOGDIR", _logDir);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("QUICKTRANSLATE_APPDATA", null);
        Environment.SetEnvironmentVariable("QUICKTRANSLATE_LOGDIR", null);
        try { Directory.Delete(_tmpDir, true); } catch { }
    }

    [Fact]
    public async Task Provider_Resolves_SameSingleton_And_OptionsReflectLoadedSettings()
    {
        var config = new ConfigurationBuilder().Build();
        var host = Host.CreateDefaultBuilder()
            .ConfigureServices((ctx, services) =>
            {
                services.AddInfrastructure(config);
            })
            .Build();

        // StartAsync must await SettingsInitializationService (eager LoadAsync).
        await host.StartAsync();

        var mgrConcrete = host.Services.GetRequiredService<SettingsManager>();
        var mgrInterface = host.Services.GetRequiredService<ISettingsManager>();
        Assert.Same(mgrConcrete, mgrInterface);

        // IOptions should reflect the loaded (or default-initialized) settings, not stale defaults.
        var opts = host.Services.GetRequiredService<IOptions<AppSettings>>().Value;
        Assert.NotNull(opts);
        Assert.Equal(HotkeyModifiers.Alt, opts.WordHotkey.Modifiers);
        Assert.Equal(KeyboardKey.D1, opts.WordHotkey.Key);
        Assert.Equal(HotkeyModifiers.Alt, opts.BlockHotkey.Modifiers);
        Assert.Equal(KeyboardKey.D2, opts.BlockHotkey.Key);
        Assert.Equal("zh-CN", opts.TargetLanguage);

        // Verify the settings file was actually created by the eager LoadAsync (not deferred).
        var settingsFile = Path.Combine(_tmpDir, "settings.json");
        Assert.True(File.Exists(settingsFile));

        // Simulate consumer funneling through async accessor: second LoadAsync returns same values.
        var reloaded = await mgrConcrete.LoadAsync();
        Assert.Equal(opts.TargetLanguage, reloaded.TargetLanguage);
        Assert.Equal(opts.WordHotkey.Modifiers, reloaded.WordHotkey.Modifiers);

        await host.StopAsync();
        host.Dispose();
    }

    [Fact]
    public async Task Build_DoesNotWaitForPendingSettingsLoad()
    {
        var config = new ConfigurationBuilder().Build();
        var load = new TaskCompletionSource<AppSettings>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = Host.CreateDefaultBuilder()
            .ConfigureServices((ctx, services) =>
            {
                services.AddInfrastructure(config);
                // Model disk/DPAPI work that has not completed yet. Build must never await it.
                services.AddSingleton(new SettingsLoadState { LoadTask = load.Task });
            });
        var build = Task.Run(() => builder.Build());
        IHost? host = null;
        try
        {
            // This is a deadlock guard, not a performance benchmark on shared CI hardware.
            host = await build.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(load.Task.IsCompleted);

            var start = host.StartAsync();
            Assert.False(start.IsCompleted);
            load.SetResult(new AppSettings { TargetLanguage = "ja" });
            await start.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("ja", host.Services.GetRequiredService<IOptions<AppSettings>>().Value.TargetLanguage);
        }
        finally
        {
            load.TrySetResult(new AppSettings());
            host ??= await build.WaitAsync(TimeSpan.FromSeconds(10));
            await host.StopAsync();
            host.Dispose();
        }
    }

    [Fact]
    public async Task StartAsync_WhenHardwareAccelerationEnabled_DoesNotInitializeOcr()
    {
        bool engineResolved = false;
        var config = new ConfigurationBuilder().Build();
        using var host = Host.CreateDefaultBuilder()
            .ConfigureServices((ctx, services) =>
            {
                services.AddInfrastructure(config);
                services.AddSingleton(new SettingsLoadState
                {
                    LoadTask = Task.FromResult(new AppSettings { UseHardwareAcceleration = true })
                });
                services.AddSingleton<PaddleOcrV6Engine>(_ =>
                {
                    engineResolved = true;
                    throw new InvalidOperationException("OCR must initialize after the host has started.");
                });
            })
            .Build();

        await host.StartAsync();

        Assert.False(engineResolved);
        var opts = host.Services.GetRequiredService<IOptions<AppSettings>>().Value;
        Assert.True(opts.UseHardwareAcceleration);

        await host.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AppHost_TranslationHandlerUsesSavedProxySetting(bool disableSystemProxy)
    {
        bool? useProxy = null;
        HttpClient? requestClient = null;
        var qwenClients = 0;
        using var host = AppHost.Build(services =>
        {
            services.AddSingleton(new SettingsLoadState
            {
                LoadTask = Task.FromResult(new AppSettings { DisableSystemProxy = disableSystemProxy })
            });
            services.AddHttpClient(nameof(QwenMtTranslationProvider))
                .ConfigureHttpClient(_ => qwenClients++);
            services.AddHttpClient<CustomOpenAiTranslationProvider>()
                .ConfigureHttpClient(client => requestClient = client)
                .ConfigurePrimaryHttpMessageHandler(sp =>
                {
                    var handler = HttpProxyHelper.CreateHandler(sp.GetRequiredService<IOptions<AppSettings>>().Value);
                    useProxy = handler.UseProxy;
                    return handler;
                });
        });

        Assert.Null(useProxy);
        await host.StartAsync();
        _ = host.Services.GetRequiredService<ITranslationRouter>();
        var dispatcher = host.Services.GetRequiredService<ITranslationProvider>();
        _ = dispatcher.Name; // L1/词典命中也需要名称，但不应启动网络连接池。
        Assert.Null(useProxy);

        var request = new TranslationRequest("word", null, "auto", "zh", TranslationMode.Word);
        // 默认配置不完整，请求在发出 HTTP 前失败，但会通过实际分发器取得保存设置对应的客户端。
        var error = await Assert.ThrowsAsync<TranslationException>(async () =>
        {
            await foreach (var _ in dispatcher.TranslateAsync(request, CancellationToken.None)) { }
        });
        Assert.Equal(TranslationErrorCode.ConfigurationRequired, error.ErrorCode);
        Assert.Equal(!disableSystemProxy, useProxy);
        Assert.Equal(0, qwenClients);
        Assert.NotNull(requestClient);
        Assert.Throws<ObjectDisposedException>(() => requestClient.CancelPendingRequests());
        await host.StopAsync();
    }
}
