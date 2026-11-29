using System.Text.Json;
using System.Text.Json.Serialization;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Cache;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure.Translation;

namespace QuickTranslate.Infrastructure.Persistence;

public class SettingsManager : ISettingsManager
{
    private readonly string _settingsFilePath;
    private readonly ISecretStore _secretStore;
    private readonly string _qwenBaseAddress;
    private readonly ILogger<SettingsManager> _logger;
    private AppSettings? _loadedSettings;
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        TypeInfoResolverChain = { JsonContext.Default }
    };

    public SettingsManager(string appDataDirectory, ISecretStore secretStore,
        string qwenBaseAddress = QwenMtOptions.DefaultBaseAddress, ILogger<SettingsManager>? logger = null)
    {
        _settingsFilePath = Path.Combine(appDataDirectory, "settings.json");
        _secretStore = secretStore;
        _qwenBaseAddress = qwenBaseAddress;
        _logger = logger ?? NullLogger<SettingsManager>.Instance;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken ct = default)
    {
        AppSettings settings;
        if (!File.Exists(_settingsFilePath))
        {
            settings = new AppSettings();
            await SaveAsync(settings, ct).ConfigureAwait(false);
        }
        else
        {
            var json = await File.ReadAllTextAsync(_settingsFilePath, ct).ConfigureAwait(false);
            settings = JsonSerializer.Deserialize<AppSettings>(json, SerializerOptions);
            if (settings == null)
            {
                settings = new AppSettings();
                await SaveAsync(settings, ct).ConfigureAwait(false);
            }
            else if (settings.CustomLlmBaseUrl is { } address &&
                     !string.Equals(address, ChatCompletionsEndpoint.WithoutQueryCredentials(address), StringComparison.Ordinal))
            {
                try
                {
                    await SaveAsync(settings, ct).ConfigureAwait(false);
                    return settings;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // SaveAsync has already sanitized the in-memory settings. The next load
                    // can retry the on-disk repair without discarding unrelated preferences.
                    LogCredentialFailure("SETTINGS_ENDPOINT_CLEANUP", ex);
                }
            }
        }

        ResolveApiKey(settings);
        _loadedSettings = settings;
        return settings;
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        if (settings.CustomLlmBaseUrl is { } address)
            settings.CustomLlmBaseUrl = ChatCompletionsEndpoint.WithoutQueryCredentials(address);

        var dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        ResolveApiKey(settings);
        var json = JsonSerializer.Serialize(settings, SerializerOptions);
        json = SanitizeSettingsJson(json);
        var tempPath = _settingsFilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        finally
        {
            try { File.Delete(tempPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogCredentialFailure("SETTINGS_TEMP_DELETE", ex);
            }
        }

        // 就地更新活跃单例，保证 IOptions<AppSettings>.Value 与磁盘一致、无需重启即可生效。
        if (_loadedSettings != null && !ReferenceEquals(_loadedSettings, settings))
        {
            _loadedSettings.ApplyFrom(settings);
        }
        else
        {
            _loadedSettings = settings;
        }
    }

    private Uri? GetEndpoint(TranslationProviderKind provider, string? endpoint)
    {
        try
        {
            return ChatCompletionsEndpoint.ForRequest(
                provider == TranslationProviderKind.QwenMt ? _qwenBaseAddress : endpoint, authenticated: true);
        }
        catch (TranslationException) { return null; }
    }

    private static string GetScope(TranslationProviderKind provider, Uri endpoint)
        // Legacy values were saved globally without provenance. Leave them untouched and
        // require re-entry for a concrete provider and endpoint.
        => "translation." + TranslationCacheKey.Sha256Hex($"{provider}|{endpoint.AbsoluteUri}");

    public void SetApiKey(TranslationProviderKind provider, string? endpoint, string? plainKey)
    {
        var key = ChatCompletionsEndpoint.NormalizeApiKey(plainKey);
        var uri = GetEndpoint(provider, endpoint);
        if (uri is null)
        {
            if (key.Length != 0)
                throw TranslationException.ConfigurationRequired("请为 API Key 配置有效的 HTTPS 地址");
            return;
        }
        var scope = GetScope(provider, uri);
        if (key.Length == 0) _secretStore.Delete(scope);
        else
        {
            ChatCompletionsEndpoint.ValidateApiKey(key, provider, uri);
            _secretStore.Save(scope, key);
        }
    }

    public string? GetApiKey(TranslationProviderKind provider, string? endpoint)
        => GetEndpoint(provider, endpoint) is { } uri ? ReadSecret(GetScope(provider, uri)) : null;

    private void ResolveApiKey(AppSettings settings)
    {
        var snapshot = settings.CaptureTranslationSettings();
        var endpoint = GetEndpoint(snapshot.Provider, snapshot.BaseUrl);
        var key = endpoint is null ? null : ReadSecret(GetScope(snapshot.Provider, endpoint));
        settings.SetResolvedApiKey(key, snapshot.Provider, key is null ? null : endpoint);
    }

    private string? ReadSecret(string scope)
    {
        try { return _secretStore.Load(scope); }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            LogCredentialFailure("SETTINGS_SECRET_READ", ex);
            return null;
        }
    }

    private void LogCredentialFailure(string code, Exception ex)
        => _logger.LogWarning("Settings operation failed [ErrorCode={ErrorCode}] [ExceptionType={ExceptionType}]",
            code, ex.GetType().Name);

    private static string SanitizeSettingsJson(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("ApiKey", out _) ||
                doc.RootElement.TryGetProperty("ResolvedApiKey", out _) ||
                doc.RootElement.TryGetProperty("IsApiKeyConfigured", out _))
            {
                var root = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json);
                if (root != null)
                {
                    root.Remove("ApiKey");
                    root.Remove("ResolvedApiKey");
                    root.Remove("IsApiKeyConfigured");
                    json = JsonSerializer.Serialize(root, SerializerOptions);
                }
            }
        }
        catch (JsonException)
        {
        }
        catch (IOException)
        {
        }
        return json;
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(HotkeyCombo))]
[JsonSerializable(typeof(TranslationQuality))]
[JsonSerializable(typeof(TranslationProviderKind))]
[JsonSerializable(typeof(HotkeyModifiers))]
[JsonSerializable(typeof(KeyboardKey))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
internal partial class JsonContext : JsonSerializerContext
{
}

