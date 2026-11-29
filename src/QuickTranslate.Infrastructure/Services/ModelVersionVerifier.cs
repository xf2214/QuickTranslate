using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using QuickTranslate.Infrastructure.AppData;

namespace QuickTranslate.Infrastructure.Services;

public class ModelVersionVerifier
{
    private readonly Lazy<Task<Selection>> _selection;

    public ModelVersionVerifier(IAppDataProvider appDataProvider, ILogger<ModelVersionVerifier> logger)
        : this(() => GetCandidateDirectories(appDataProvider), logger, FindBundledManifest)
    {
    }

    internal ModelVersionVerifier(Func<IReadOnlyList<string>> getCandidates, ILogger logger,
        Func<string?>? findBundledManifest = null)
    {
        _selection = new Lazy<Task<Selection>>(() => Task.Run(() => Select(getCandidates(), findBundledManifest?.Invoke(), logger)));
    }

    private Selection? CompletedSelection =>
        _selection.IsValueCreated && _selection.Value.IsCompletedSuccessfully ? _selection.Value.Result : null;

    public bool HasCompletedVerification => CompletedSelection != null;
    public string? SelectedModelsDirectory => CompletedSelection?.Directory;
    public ModelVersionInfo? LoadedVersion => CompletedSelection?.Version;
    public IReadOnlyDictionary<string, bool> Sha256Match => CompletedSelection?.Hashes ?? EmptyHashes;
    public bool AllSha256Matched => SelectedModelsDirectory != null && LoadedVersion != null;

    private static readonly Dictionary<string, bool> EmptyHashes = new();

    public void Verify() => _selection.Value.GetAwaiter().GetResult();

    internal async Task<string?> VerifyAsync(CancellationToken ct = default)
        => (await _selection.Value.WaitAsync(ct).ConfigureAwait(false)).Directory;

    private static IReadOnlyList<string> GetCandidateDirectories(IAppDataProvider appDataProvider)
    {
        return [Path.Combine(appDataProvider.GetAppDataDirectory(), "models"), .. GetBundledDirectories()];
    }

    private static List<string> GetBundledDirectories()
    {
        var directories = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "assets", "models"),
            Path.Combine(AppContext.BaseDirectory, "models")
        };
        if (Environment.GetEnvironmentVariable("QUICKTRANSLATE_DISABLE_DEV_MODEL_PATHS") != "1")
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (var depth = 0; dir != null && depth < 8; depth++, dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "QuickTranslate.sln")))
                {
                    directories.Add(Path.Combine(dir.FullName, "assets", "models"));
                    break;
                }
            }
        }
        return directories;
    }

    internal static string? FindBundledManifest() => GetBundledDirectories()
        .Select(dir => Path.Combine(dir, "version.json"))
        .FirstOrDefault(File.Exists);

    private static Selection Select(IReadOnlyList<string> candidates, string? bundledManifest, ILogger logger)
    {
        ModelVersionInfo? pinnedVersion = null;
        if (bundledManifest != null)
        {
            try { pinnedVersion = ReadManifest(bundledManifest); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                logger.LogWarning(ex, "Could not read bundled OCR model manifest");
                return new Selection(null, null, EmptyHashes);
            }
        }

        string? legacyDirectory = null;
        foreach (var dir in candidates)
        {
            if (!RequiredFilesExist(dir)) continue;
            var manifest = Path.Combine(dir, "version.json");
            if (pinnedVersion == null && !File.Exists(manifest))
            {
                legacyDirectory ??= dir;
                continue;
            }

            try
            {
                var version = pinnedVersion ?? ReadManifest(manifest);
                var hashes = new Dictionary<string, bool>();
                if (VerifyAssets(dir, version, hashes))
                {
                    logger.LogInformation("Verified OCR models in {ModelDir}", dir);
                    return new Selection(dir, version, hashes);
                }
                logger.LogWarning("OCR model integrity check failed in {ModelDir}", dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                logger.LogWarning(ex, "Could not verify OCR model files in {ModelDir}", dir);
            }
        }

        if (legacyDirectory != null)
        {
            logger.LogInformation("Using OCR model files without a manifest in {ModelDir}", legacyDirectory);
        }
        else
        {
            logger.LogWarning("No complete OCR model set found in the configured model directories");
        }
        return new Selection(legacyDirectory, null, EmptyHashes);
    }

    internal static bool RequiredFilesExist(string directory) =>
        File.Exists(Path.Combine(directory, "det.onnx")) &&
        File.Exists(Path.Combine(directory, "rec.onnx")) &&
        File.Exists(Path.Combine(directory, "ppocr_keys.txt"));

    internal static ModelVersionInfo ReadManifest(string path)
    {
        using var stream = File.OpenRead(path);
        var manifest = JsonSerializer.Deserialize<ModelVersionInfo>(stream);
        if (manifest?.SchemaVersion != 1)
            throw new InvalidDataException("Unsupported OCR model manifest");
        return manifest;
    }

    internal static bool VerifyAssets(string directory, ModelVersionInfo version, IDictionary<string, bool>? hashes = null)
    {
        bool det = VerifyAsset(Path.Combine(directory, "det.onnx"), version.Det, "det", "onnx");
        bool rec = VerifyAsset(Path.Combine(directory, "rec.onnx"), version.Rec, "rec", "onnx");
        bool keys = VerifyAsset(Path.Combine(directory, "ppocr_keys.txt"), version.Keys, "ppocr_keys", "txt");
        string classifierPath = Path.Combine(directory, "cls.onnx");
        bool cls = !File.Exists(classifierPath) || string.IsNullOrWhiteSpace(version.Cls?.Sha256) ||
            VerifyAsset(classifierPath, version.Cls, "cls", "onnx");
        if (hashes != null)
        {
            hashes["det"] = det;
            hashes["rec"] = rec;
            hashes["keys"] = keys;
            hashes["cls"] = cls;
        }
        return det && rec && keys && cls;
    }

    internal static bool VerifyAsset(string path, ModelAssetInfo? asset, string name, string format)
    {
        if (asset?.Name != name || asset.Format != format ||
            asset.Sha256 is not { Length: 64 } expected || !expected.All(Uri.IsHexDigit) ||
            !File.Exists(path))
            return false;

        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream));
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    public string GetSummaryText()
    {
        var selected = CompletedSelection;
        if (selected == null) return "正在检查 OCR 模型";
        if (selected.Directory == null) return "没有可用的 OCR 模型文件";
        if (selected.Version == null) return "OCR 模型没有版本清单";
        return $"det: {selected.Version.Det?.Version}\n" +
            $"rec: {selected.Version.Rec?.Version}\n" +
            $"keys: {selected.Version.Keys?.Version}\n" +
            selected.Version.Note;
    }

    private sealed record Selection(string? Directory, ModelVersionInfo? Version, IReadOnlyDictionary<string, bool> Hashes);
}

public class ModelVersionInfo
{
    [JsonPropertyName("schemaVersion")] public int SchemaVersion { get; set; }
    [JsonPropertyName("det")] public ModelAssetInfo? Det { get; set; }
    [JsonPropertyName("rec")] public ModelAssetInfo? Rec { get; set; }
    [JsonPropertyName("keys")] public ModelAssetInfo? Keys { get; set; }
    [JsonPropertyName("cls")] public ModelAssetInfo? Cls { get; set; }
    [JsonPropertyName("note")] public string? Note { get; set; }
}

public class ModelAssetInfo
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("format")] public string? Format { get; set; }
    [JsonPropertyName("version")] public string? Version { get; set; }
    [JsonPropertyName("sha256")] public string? Sha256 { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("optional")] public bool Optional { get; set; }
}
