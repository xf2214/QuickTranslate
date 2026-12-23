using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using QuickTranslate.Core.Options;
using QuickTranslate.Core.Translation;

namespace QuickTranslate.Core.Cache;

public static class TranslationCacheKey
{
    public static string Normalize(string key) =>
        string.IsNullOrWhiteSpace(key) ? "" : key.Trim().Normalize(NormalizationForm.FormC);

    public static string Build(string srcLang, string dstLang, TranslationMode mode, string normalizedText)
        => Normalize($"{srcLang}|{dstLang}|{(int)mode}|{normalizedText}");

    public static string BuildLegacy(string text, string lang)
        => $"{(text ?? string.Empty).Trim().ToLowerInvariant()}||{(lang ?? string.Empty).Trim().ToLowerInvariant()}";

    /// <summary>
    /// Versioned identity for router results. Older versions can contain demo translations.
    /// Keep case-sensitive source/model data inside a digest so
    /// keys are unambiguous and do not expose OCR text or credentials.
    /// </summary>
    public static string BuildForRequest(string text, string targetLang, TranslationMode mode,
        AppSettings settings, string providerName)
        => BuildForRequest(text, targetLang, mode, settings.CaptureTranslationSettings(), providerName);

    public static string BuildForRequest(string text, string targetLang, TranslationMode mode,
        AppSettings.TranslationSettingsSnapshot settings, string providerName)
    {
        var payload = JsonSerializer.Serialize(new
        {
            Text = (text ?? string.Empty).Trim().Normalize(NormalizationForm.FormC),
            Provider = providerName,
            Kind = 0, // Preserve the original custom endpoint cache format.
            Quality = settings.Quality,
            BaseUrl = (settings.BaseUrl ?? string.Empty).Trim(),
            Model = (settings.Model ?? string.Empty).Trim(),
            // Keep authenticated and anonymous results distinct without including the key itself.
            HasCredentials = settings.HasCredentials,
            settings.RequireApiKey,
            settings.UseStreaming,
            settings.SendTemperature
        });
        // Preserve existing cache entries for default requests.
        if (settings.ReasoningEffort != ReasoningEffort.Default)
            payload += "|reasoning_effort=" + settings.ReasoningEffort;
        // Refresh block translations for the new terminology and OCR rules.
        var version = mode == TranslationMode.Word ? "v5:" : "v6:";
        return Build("auto", (targetLang ?? string.Empty).Trim().ToLowerInvariant(), mode,
            version + Sha256Hex(payload));
    }

    public static string Sha256Hex(string payload)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload ?? ""));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
