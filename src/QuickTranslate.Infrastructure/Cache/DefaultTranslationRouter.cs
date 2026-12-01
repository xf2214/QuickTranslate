using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Cache;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.Translation;

namespace QuickTranslate.Infrastructure.Cache;

public class DefaultTranslationRouter : ITranslationRouter
{
    private readonly ITranslationCache _cache;
    private readonly ITranslationL2Cache? _l2Cache;
    private readonly ILocalDictionary _dictionary;
    private readonly ITranslationProvider _provider;
    private readonly IOptions<AppSettings> _settings;
    private readonly ILogger<DefaultTranslationRouter> _logger;

    public DefaultTranslationRouter(
        ITranslationCache cache,
        ILocalDictionary dictionary,
        ITranslationProvider provider,
        IOptions<AppSettings> settings,
        ILogger<DefaultTranslationRouter> logger,
        ITranslationL2Cache? l2Cache = null)
    {
        _cache = cache;
        _dictionary = dictionary;
        _provider = provider;
        _settings = settings;
        _logger = logger;
        _l2Cache = l2Cache;
    }

    public async Task<TranslationResult> TranslateWordAsync(string word, string targetLang, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var identity = CaptureCacheIdentity(word, targetLang, TranslationMode.Word);
        var normalizedKey = identity.Key;

        if (_cache.TryGet(normalizedKey, out var cached))
        {
            _logger.LogDebug("L1 word cache hit");
            return cached with { FromCache = true };
        }

        var dictionaryHit = _dictionary.TryLookup(word, targetLang, out var dictResult);
        ct.ThrowIfCancellationRequested();
        if (dictionaryHit)
        {
            _logger.LogDebug("Local dictionary hit");
            // 本地词典是确定性、O(1) 内存查找：只写 L1 内存热缓存（重复词直接命中），
            // 不必持久化到 SQLite L2，避免多余写盘并挤占在线译文的缓存容量。
            dictResult = dictResult with { NormalizedKey = normalizedKey };
            _cache.Add(normalizedKey, dictResult);
            return dictResult;
        }

        var l2Result = await TryReadL2Async(normalizedKey, ct);
        if (l2Result != null && IsCurrent(identity))
        {
            _logger.LogDebug("L2 word cache hit");
            _cache.Add(normalizedKey, l2Result);
            return l2Result with { FromCache = true };
        }

        _logger.LogDebug("Calling online provider for word");

        // L2 lookup can yield to the settings UI. Bind the online result to the settings
        // the provider is about to read, rather than the identity used for the earlier lookup.
        identity = CaptureCacheIdentity(word, targetLang, TranslationMode.Word);
        normalizedKey = identity.Key;

        var request = new TranslationRequest(
            Text: word,
            Context: null,
            SourceLanguage: "auto",
            TargetLanguage: targetLang,
            Mode: TranslationMode.Word,
            OperationId: Guid.NewGuid(),
            Quality: identity.Quality);

        var fullTranslation = await ConsumeFullTranslationAsync(request, ct);
        var result = new TranslationResult(
            NormalizedKey: normalizedKey,
            SourceText: word,
            TargetText: fullTranslation,
            TargetLanguage: targetLang,
            FromCache: false,
            FromDictionary: false,
            NeedsOnline: true);

        if (IsCurrent(identity))
        {
            _cache.Add(normalizedKey, result);
            await TryWriteL2Async(normalizedKey, result, ct);
        }
        return result;
    }

    public Task<TranslationResult> TranslateBlockAsync(string blockText, string targetLang, CancellationToken ct = default)
        => TranslateBlockStreamAsync(blockText, targetLang, onChunk: null, ct);

    public async Task<TranslationResult> TranslateBlockStreamAsync(
        string blockText,
        string targetLang,
        Action<string>? onChunk = null,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var identity = CaptureCacheIdentity(blockText, targetLang, TranslationMode.Block);
        var normalizedKey = identity.Key;

        if (_cache.TryGet(normalizedKey, out var cached))
        {
            _logger.LogDebug("L1 block cache hit");
            var cachedResult = cached with { FromCache = true };
            if (!string.IsNullOrEmpty(cachedResult.TargetText))
                onChunk?.Invoke(cachedResult.TargetText);
            return cachedResult;
        }

        var l2Result = await TryReadL2Async(normalizedKey, ct);
        if (l2Result != null && IsCurrent(identity))
        {
            _logger.LogDebug("L2 block cache hit");
            _cache.Add(normalizedKey, l2Result);
            var l2CachedResult = l2Result with { FromCache = true };
            if (!string.IsNullOrEmpty(l2CachedResult.TargetText))
                onChunk?.Invoke(l2CachedResult.TargetText);
            return l2CachedResult;
        }

        _logger.LogDebug("Calling online provider for block");

        identity = CaptureCacheIdentity(blockText, targetLang, TranslationMode.Block);
        normalizedKey = identity.Key;

        var request = new TranslationRequest(
            Text: blockText,
            Context: null,
            SourceLanguage: "auto",
            TargetLanguage: targetLang,
            Mode: TranslationMode.Block,
            OperationId: Guid.NewGuid(),
            Quality: identity.Quality);

        var fullTranslation = await ConsumeTranslationStreamAsync(request, onChunk, ct);
        var result = new TranslationResult(
            NormalizedKey: normalizedKey,
            SourceText: blockText,
            TargetText: fullTranslation,
            TargetLanguage: targetLang,
            FromCache: false,
            FromDictionary: false,
            NeedsOnline: true);

        if (IsCurrent(identity))
        {
            _cache.Add(normalizedKey, result);
            await TryWriteL2Async(normalizedKey, result, ct);
        }
        return result;
    }

    private async Task<TranslationResult?> TryReadL2Async(string key, CancellationToken ct)
    {
        if (_l2Cache == null) return null;
        try
        {
            var result = await _l2Cache.TryGetAsync(key, ct);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (IsRecoverableCacheFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogWarning("Optional cache read skipped [ErrorCode=CACHE_L2_READ] [ExceptionType={ExceptionType}]", ex.GetType().Name);
            return null;
        }
    }

    private async Task TryWriteL2Async(string key, TranslationResult result, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_l2Cache == null) return;
        try
        {
            await _l2Cache.AddAsync(key, result, ct);
            ct.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (IsRecoverableCacheFailure(ex))
        {
            ct.ThrowIfCancellationRequested();
            _logger.LogWarning("Optional cache write skipped [ErrorCode=CACHE_L2_WRITE] [ExceptionType={ExceptionType}]", ex.GetType().Name);
        }
    }

    private static bool IsRecoverableCacheFailure(Exception exception) => exception is
        Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or
        System.Text.Json.JsonException or InvalidOperationException;

    private sealed record CacheIdentity(string Key, TranslationQuality Quality, long Revision, AppSettings Settings);

    private CacheIdentity CaptureCacheIdentity(string text, string targetLang, TranslationMode mode)
    {
        var settings = _settings.Value;
        while (true)
        {
            var snapshot = settings.CaptureTranslationSettings();
            var (providerName, cacheSettings) = _provider switch
            {
                TranslationProviderDispatcher dispatcher => dispatcher.CaptureCacheIdentity(snapshot),
                QwenMtTranslationProvider qwen => qwen.CaptureCacheIdentity(snapshot),
                _ => (_provider.Name, snapshot)
            };
            if (snapshot.Revision != settings.TranslationSettingsRevision) continue;
            return new(TranslationCacheKey.BuildForRequest(text, targetLang, mode, cacheSettings, providerName),
                snapshot.Quality, snapshot.Revision, settings);
        }
    }

    private bool IsCurrent(CacheIdentity identity)
        => ReferenceEquals(identity.Settings, _settings.Value)
           && identity.Settings.TranslationSettingsRevision == identity.Revision;

    private async Task<string> ConsumeFullTranslationAsync(TranslationRequest request, CancellationToken ct)
        => await ConsumeTranslationStreamAsync(request, onChunk: null, ct);

    private async Task<string> ConsumeTranslationStreamAsync(
        TranslationRequest request,
        Action<string>? onChunk,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        string? finalText = null;
        await foreach (var chunk in _provider.TranslateAsync(request, ct))
        {
            if (!string.IsNullOrEmpty(chunk.TextDelta))
            {
                sb.Append(chunk.TextDelta);
                onChunk?.Invoke(chunk.TextDelta);
            }

            if (chunk.IsFinal && !string.IsNullOrWhiteSpace(chunk.FullTranslation))
            {
                finalText = chunk.FullTranslation;
                break;
            }
        }

        var full = finalText ?? sb.ToString();
        // 空/纯空白在线结果视为响应异常：若不拦截，空译文会写入 L1/L2 缓存，
        // 导致同一 key 后续永远命中空结果、弹窗长期空白。
        if (string.IsNullOrWhiteSpace(full))
        {
            throw TranslationException.InvalidResponse("翻译服务返回内容为空");
        }

        return full;
    }

}
