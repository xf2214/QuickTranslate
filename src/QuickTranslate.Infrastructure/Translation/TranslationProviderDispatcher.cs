using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.Infrastructure.Translation;

/// <summary>
/// 翻译提供方分发器：按 AppSettings.TranslationProvider 把请求路由到
/// 自定义 OpenAI 兼容大模型或 Qwen-MT（DashScope）。设置保存后立即生效，
/// 无需重启（AppSettings 单例被 SettingsManager 就地更新）。
/// </summary>
public class TranslationProviderDispatcher : ITranslationProvider
{
    private readonly IServiceScopeFactory? _scopeFactory;
    private readonly CustomOpenAiTranslationProvider? _custom;
    private readonly QwenMtTranslationProvider? _qwenMt;
    private readonly IOptions<QwenMtOptions>? _qwenOptions;
    private readonly IOptions<AppSettings> _settings;
    private readonly ILogger<TranslationProviderDispatcher> _logger;

    public TranslationProviderDispatcher(
        CustomOpenAiTranslationProvider custom,
        QwenMtTranslationProvider qwenMt,
        IOptions<AppSettings> settings,
        ILogger<TranslationProviderDispatcher> logger)
    {
        _custom = custom;
        _qwenMt = qwenMt;
        _settings = settings;
        _logger = logger;
    }

    internal TranslationProviderDispatcher(
        IServiceScopeFactory scopeFactory,
        IOptions<AppSettings> settings,
        IOptions<QwenMtOptions> qwenOptions,
        ILogger<TranslationProviderDispatcher> logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings;
        _qwenOptions = qwenOptions;
        _logger = logger;
    }

    public string Name => _settings.Value.TranslationProvider == TranslationProviderKind.QwenMt
        ? QwenMtTranslationProvider.ProviderName : CustomOpenAiTranslationProvider.ProviderName;

    internal (string Provider, AppSettings.TranslationSettingsSnapshot Settings) CaptureCacheIdentity(
        AppSettings.TranslationSettingsSnapshot settings)
    {
        if (settings.Provider != TranslationProviderKind.QwenMt)
            return (CustomOpenAiTranslationProvider.ProviderName, settings);

        return _qwenMt?.CaptureCacheIdentity(settings) ??
            QwenMtTranslationProvider.CaptureCacheIdentity(_qwenOptions!.Value, settings);
    }

    public async IAsyncEnumerable<TranslationChunk> TranslateAsync(
        TranslationRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var kind = _settings.Value.TranslationProvider;
        // 作用域覆盖完整响应流。客户端在完成、取消或调用方提前停止枚举时释放，工厂继续复用底层连接。
        using var scope = _scopeFactory?.CreateScope();
        ITranslationProvider provider = kind == TranslationProviderKind.QwenMt
            ? _qwenMt ?? scope!.ServiceProvider.GetRequiredService<QwenMtTranslationProvider>()
            : _custom ?? scope!.ServiceProvider.GetRequiredService<CustomOpenAiTranslationProvider>();
        _logger.LogDebug("Translation routed to {Provider} (kind={Kind})",
            provider.Name, kind);

        await foreach (var chunk in provider.TranslateAsync(request, ct))
        {
            yield return chunk;
        }
    }
}
