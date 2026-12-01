using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.Infrastructure.Translation;

public class QwenMtOptions
{
    public const string DefaultBaseAddress = "https://dashscope.aliyuncs.com/compatible-mode/v1";
    /// <summary>Qwen-MT OpenAI 兼容端点基地址，真实请求 POST {BaseAddress}/chat/completions。</summary>
    public string BaseAddress { get; set; } = DefaultBaseAddress;
    public string ApiKey { get; set; } = "";
    public Dictionary<TranslationQuality, string> ModelMap { get; set; } = new()
    {
        [TranslationQuality.Fast] = "qwen-mt-lite",
        [TranslationQuality.Balanced] = "qwen-mt-flash",
        [TranslationQuality.Best] = "qwen-mt-plus",
    };
    public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(30);

    // 独立构造的测试/演示可显式打开，桌面应用使用真实 Provider。
    public bool MockMode { get; set; } = false;
    public int MockChunkCount { get; set; } = 4;
    public int MockChunkIntervalMs { get; set; } = 80;
}

internal class QwenMtMessage
{
    [JsonPropertyName("role")]
    public string Role { get; set; } = "user";

    [JsonPropertyName("content")]
    public string Content { get; set; } = "";
}

internal class QwenMtTranslationOptions
{
    [JsonPropertyName("source_lang")]
    public string SourceLang { get; set; } = "auto";

    [JsonPropertyName("target_lang")]
    public string TargetLang { get; set; } = "";
}

/// <summary>
/// Qwen-MT 只接受一条 user 消息。文本块通过 translation_options 设置语种，
/// 单词模式通过自定义提示词同时指定语种和词典条目格式。
/// </summary>
internal class QwenMtRequestBody
{
    [JsonPropertyName("model")]
    public string Model { get; set; } = "";

    [JsonPropertyName("messages")]
    public List<QwenMtMessage> Messages { get; set; } = new();

    [JsonPropertyName("translation_options")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public QwenMtTranslationOptions? TranslationOptions { get; set; }
}

public class QwenMtTranslationProvider : ITranslationProvider, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly IOptions<QwenMtOptions> _opts;
    private readonly ILogger<QwenMtTranslationProvider> _logger;
    private readonly IOptions<AppSettings>? _appSettings;

    internal const string ProviderName = "Qwen-MT";
    public string Name => ProviderName;

    internal (string Provider, AppSettings.TranslationSettingsSnapshot Settings) CaptureCacheIdentity(
        AppSettings.TranslationSettingsSnapshot settings)
    {
        var options = _opts.Value;
        return CaptureCacheIdentity(options, settings, mockMode: _appSettings is null && options.MockMode);
    }

    internal static (string Provider, AppSettings.TranslationSettingsSnapshot Settings) CaptureCacheIdentity(
        QwenMtOptions options, AppSettings.TranslationSettingsSnapshot settings, bool mockMode = false)
    {
        string endpoint = "";
        if (!mockMode)
        {
            try { endpoint = ChatCompletionsEndpoint.ForRequest(options.BaseAddress, authenticated: true).AbsoluteUri; }
            catch (TranslationException) { /* Invalid online configuration must not block dictionary hits. */ }
        }

        return (mockMode ? ProviderName + "/mock" : ProviderName + "/deployment-v1", settings with
        {
            BaseUrl = endpoint,
            Model = mockMode ? "" : SelectModel(options, settings.Quality),
            RequireApiKey = true,
            UseStreaming = false,
            SendTemperature = false
        });
    }

    public void Dispose() => _httpClient.Dispose();

    public QwenMtTranslationProvider(
        HttpClient httpClient,
        IOptions<QwenMtOptions> opts,
        ILogger<QwenMtTranslationProvider> logger,
        IOptions<AppSettings>? appSettings = null)
    {
        _httpClient = httpClient;
        _opts = opts;
        _logger = logger;
        _appSettings = appSettings;
    }

    // API Key 实时读取 AppSettings 单例（设置窗口保存后就地更新），与 CustomOpenAi 一致；
    // 未注入 AppSettings（如旧测试直接构造）时回退到 QwenMtOptions 首次解析快照。
    public async IAsyncEnumerable<TranslationChunk> TranslateAsync(
        TranslationRequest req,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var opts = _opts.Value;
        if (_appSettings is null && opts.MockMode)
        {
            await foreach (var c in MockStream(req, ct))
            {
                yield return c;
            }
            yield break;
        }

        var config = _appSettings?.Value.CaptureTranslationRequestSettings();
        if (config is not null && config.Settings.Provider != TranslationProviderKind.QwenMt)
            throw TranslationException.ConfigurationRequired("翻译服务已切换，请重试");
        if (config is not null && config.ApiKeyScope is null)
            throw TranslationException.ConfigurationRequired("缺少此服务的 API Key，请打开设置填写");

        var endpoint = ChatCompletionsEndpoint.ForRequest(opts.BaseAddress, authenticated: true);
        var apiKey = ChatCompletionsEndpoint.NormalizeApiKey(config is null ? opts.ApiKey : config.ApiKey);
        ChatCompletionsEndpoint.ValidateApiKey(apiKey, TranslationProviderKind.QwenMt, endpoint, config?.ApiKeyScope);

        await foreach (var c in RealHttpTranslateAsync(req, opts, endpoint, apiKey, ct))
        {
            yield return c;
        }
    }

    internal async IAsyncEnumerable<TranslationChunk> MockStream(
        TranslationRequest req,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var opts = _opts.Value;
        string fullText;

        if (string.IsNullOrWhiteSpace(req.Text))
        {
            fullText = "[示例]";
        }
        else
        {
            var isChinese = req.Text.Any(c => c >= 0x4e00 && c <= 0x9fff);
            if (req.TargetLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase))
            {
                fullText = isChinese ? req.Text : $"[译文]{req.Text}";
            }
            else
            {
                fullText = isChinese ? $"[Trans]{req.Text}" : req.Text;
            }
        }

        var chunks = SplitIntoChunks(fullText, opts.MockChunkCount);
        var sb = new StringBuilder();

        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i > 0 && opts.MockChunkIntervalMs > 0)
            {
                await Task.Delay(opts.MockChunkIntervalMs, ct).ConfigureAwait(false);
            }

            sb.Append(chunks[i]);
            bool isFinal = i == chunks.Count - 1;
            yield return new TranslationChunk(
                TextDelta: chunks[i],
                IsFinal: isFinal,
                FullTranslation: isFinal ? sb.ToString() : null);
        }
    }

    private static List<string> SplitIntoChunks(string text, int chunkCount)
    {
        if (chunkCount <= 1 || text.Length <= chunkCount)
        {
            return new List<string> { text };
        }

        var result = new List<string>(chunkCount);
        int baseSize = text.Length / chunkCount;
        int remainder = text.Length % chunkCount;
        int idx = 0;

        for (int i = 0; i < chunkCount; i++)
        {
            int size = baseSize + (i < remainder ? 1 : 0);
            if (size <= 0) size = 1;
            if (idx + size > text.Length) size = text.Length - idx;
            if (size <= 0) break;
            result.Add(text.Substring(idx, size));
            idx += size;
        }

        if (idx < text.Length)
        {
            result[result.Count - 1] += text.Substring(idx);
        }

        return result;
    }

    private async IAsyncEnumerable<TranslationChunk> RealHttpTranslateAsync(
        TranslationRequest req, QwenMtOptions opts, Uri endpoint, string apiKey, [EnumeratorCancellation] CancellationToken ct)
    {
        var model = SelectModel(opts, req.Quality);
        if (model.Length == 0)
            throw TranslationException.ConfigurationRequired("缺少 Qwen-MT 模型配置");
        var sourceLang = MapToApiLanguage(req.SourceLanguage);
        var targetLang = MapToApiLanguage(req.TargetLanguage);
        var isWord = req.Mode == TranslationMode.Word;
        // https://www.alibabacloud.com/help/en/model-studio/machine-translation#custom-prompts
        var content = isWord
            ? WordTranslationPrompt.Build(req, sourceLang, targetLang == "Chinese" ? "Simplified Chinese" : targetLang)
                + $"\n\nSource text:\n{req.Text}"
            : req.Text;
        var body = new QwenMtRequestBody
        {
            Model = model,
            Messages = new List<QwenMtMessage> { new() { Role = "user", Content = content } },
            TranslationOptions = isWord ? null : new QwenMtTranslationOptions
            {
                SourceLang = sourceLang,
                TargetLang = targetLang,
            }
        };
        // Qwen-MT keeps its dedicated, non-streaming protocol.
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        await foreach (var chunk in TranslationHttp.SendAsync(_httpClient, request, opts.Timeout, ct).ConfigureAwait(false))
            yield return chunk;
    }

    private static string SelectModel(QwenMtOptions options, TranslationQuality quality)
        => (options.ModelMap.GetValueOrDefault(quality) ?? options.ModelMap.GetValueOrDefault(TranslationQuality.Fast) ?? "").Trim();

    /// <summary>
    /// 把 BCP-47 语种代码映射为 Qwen-MT translation_options 要求的英文全称
    /// （如 zh-CN→Chinese、en→English）；auto/未知值原样透传。
    /// 不复用 CustomOpenAi.LanguageName：那里 zh→“Simplified Chinese”是为提示词设计，
    /// 与官方 translation_options 的语种名不一致。
    /// </summary>
    internal static string MapToApiLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang)) return "auto";
        var l = lang.Trim().ToLowerInvariant();
        if (l == "auto") return "auto";
        if (l.StartsWith("zh", StringComparison.Ordinal)) return "Chinese";
        if (l.StartsWith("en", StringComparison.Ordinal)) return "English";
        if (l.StartsWith("ja", StringComparison.Ordinal)) return "Japanese";
        if (l.StartsWith("ko", StringComparison.Ordinal)) return "Korean";
        if (l.StartsWith("fr", StringComparison.Ordinal)) return "French";
        if (l.StartsWith("de", StringComparison.Ordinal)) return "German";
        if (l.StartsWith("es", StringComparison.Ordinal)) return "Spanish";
        if (l.StartsWith("ru", StringComparison.Ordinal)) return "Russian";
        if (l.StartsWith("pt", StringComparison.Ordinal)) return "Portuguese";
        if (l.StartsWith("it", StringComparison.Ordinal)) return "Italian";
        if (l.StartsWith("th", StringComparison.Ordinal)) return "Thai";
        if (l.StartsWith("vi", StringComparison.Ordinal)) return "Vietnamese";
        if (l.StartsWith("ar", StringComparison.Ordinal)) return "Arabic";
        if (l.StartsWith("id", StringComparison.Ordinal)) return "Indonesian";
        return lang; // 已是英文全称（如 "Chinese"）或未知语种，原样传递
    }

}
