using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Options;
using QuickTranslate.Infrastructure.AppData;

namespace QuickTranslate.Infrastructure.Services;

public interface IModelDownloader
{
    string TargetDirectory { get; }
    bool AllModelFilesExist();
    IReadOnlyDictionary<string, bool> GetFileExistsMap();
    Task<bool> DownloadAsync(IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default);
    bool VerifySha256();
}

public record ModelDownloadProgress(
    string CurrentFile,
    int CurrentIndex,
    int TotalFiles,
    long BytesRead,
    long? TotalBytes,
    double OverallPercent)
{
    public string Stage => TotalFiles == 0 ? "空闲" :
        CurrentIndex < TotalFiles ? $"下载 {CurrentFile} ({CurrentIndex + 1}/{TotalFiles})" : "校验中";
}

public class ModelDownloader : IModelDownloader
{
    private static readonly string[] PublishedFiles = ["det.onnx", "rec.onnx", "ppocr_keys.txt", "cls.onnx", "version.json"];
    private readonly ILogger<ModelDownloader> _logger;
    private readonly IOptions<AppSettings>? _appSettings;
    private readonly Func<string?> _findManifest;
    private readonly Func<HttpClient> _createClient;
    private readonly SemaphoreSlim _downloadGate = new(1, 1);

    public string TargetDirectory { get; }

    public ModelDownloader(IAppDataProvider appDataProvider, ILogger<ModelDownloader> logger, IOptions<AppSettings>? appSettings = null)
        : this(appDataProvider, logger, appSettings, ModelVersionVerifier.FindBundledManifest, null)
    {
    }

    internal ModelDownloader(
        IAppDataProvider appDataProvider, ILogger<ModelDownloader> logger, IOptions<AppSettings>? appSettings,
        Func<string?> findManifest, Func<HttpClient>? createClient)
    {
        _logger = logger;
        _appSettings = appSettings;
        _findManifest = findManifest;
        _createClient = createClient ?? CreateHttpClient;
        TargetDirectory = Path.Combine(appDataProvider.GetAppDataDirectory(), "models");
        Directory.CreateDirectory(TargetDirectory);
    }

    internal HttpClient CreateHttpClient()
    {
        var disable = _appSettings?.Value.DisableSystemProxy ?? true;
        var handler = new SocketsHttpHandler { UseProxy = !disable };
        return new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(20) };
    }

    public HttpClient CreateHttpClientForTest() => CreateHttpClient();

    public IReadOnlyDictionary<string, bool> GetFileExistsMap() => PublishedFiles[..^1]
        .ToDictionary(name => name, name => File.Exists(Path.Combine(TargetDirectory, name)), StringComparer.OrdinalIgnoreCase);

    public bool AllModelFilesExist() => ModelVersionVerifier.RequiredFilesExist(TargetDirectory);

    public async Task<bool> DownloadAsync(IProgress<ModelDownloadProgress>? progress = null, CancellationToken ct = default)
    {
        bool entered = false;
        string? stagingDirectory = null;
        try
        {
            await _downloadGate.WaitAsync(ct).ConfigureAwait(false);
            entered = true;
            string manifestPath = _findManifest() ?? throw new InvalidDataException("Bundled model manifest is missing");
            var manifest = ModelVersionVerifier.ReadManifest(manifestPath);
            if (ModelVersionVerifier.VerifyAssets(TargetDirectory, manifest))
            {
                if (!VerifySha256())
                    File.Copy(manifestPath, Path.Combine(TargetDirectory, "version.json"), overwrite: true);
                return true;
            }

            stagingDirectory = TargetDirectory + ".download-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(stagingDirectory);
            using var http = _createClient();

            var assets = new[]
            {
                (Asset: manifest.Det, Name: "det", Format: "onnx"),
                (Asset: manifest.Rec, Name: "rec", Format: "onnx"),
                (Asset: manifest.Keys, Name: "ppocr_keys", Format: "txt")
            };
            for (var index = 0; index < assets.Length; index++)
            {
                ct.ThrowIfCancellationRequested();
                var (asset, name, format) = assets[index];
                string fileName = name + "." + format;
                string installed = Path.Combine(TargetDirectory, fileName);
                string staged = Path.Combine(stagingDirectory, fileName);
                if (ModelVersionVerifier.VerifyAsset(installed, asset, name, format))
                {
                    File.Copy(installed, staged);
                    continue;
                }

                if (!Uri.TryCreate(asset?.Url, UriKind.Absolute, out var source) || source.Scheme != Uri.UriSchemeHttps)
                    throw new InvalidDataException($"Model download URL missing or invalid for {fileName}");

                progress?.Report(new ModelDownloadProgress(fileName, index, assets.Length, 0, null, index * 100.0 / assets.Length));
                if (name == "ppocr_keys" && source.AbsolutePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    string archive = Path.Combine(stagingDirectory, "dictionary.zip");
                    await DownloadFileAsync(http, source, archive, ct).ConfigureAwait(false);
                    if (!GenerateDictFromZipYml(archive, staged))
                        throw new InvalidDataException("Could not extract the OCR dictionary");
                    File.Delete(archive);
                }
                else
                {
                    await DownloadFileAsync(http, source, staged, ct).ConfigureAwait(false);
                }
            }

            string installedClassifier = Path.Combine(TargetDirectory, "cls.onnx");
            if (File.Exists(installedClassifier) &&
                (string.IsNullOrWhiteSpace(manifest.Cls?.Sha256) ||
                 ModelVersionVerifier.VerifyAsset(installedClassifier, manifest.Cls, "cls", "onnx")))
            {
                File.Copy(installedClassifier, Path.Combine(stagingDirectory, "cls.onnx"));
            }

            File.Copy(manifestPath, Path.Combine(stagingDirectory, "version.json"));
            progress?.Report(new ModelDownloadProgress("verify", assets.Length, assets.Length, 0, null, 100.0));
            if (!ModelVersionVerifier.VerifyAssets(stagingDirectory, manifest))
                throw new InvalidDataException("Downloaded OCR model set does not match the bundled manifest");

            ct.ThrowIfCancellationRequested();
            PublishStagedModels(stagingDirectory);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Model download failed");
            return false;
        }
        finally
        {
            if (stagingDirectory != null && Directory.Exists(stagingDirectory))
            {
                try { Directory.Delete(stagingDirectory, recursive: true); }
                catch (IOException ex) { _logger.LogWarning(ex, "Could not remove model download staging directory"); }
                catch (UnauthorizedAccessException ex) { _logger.LogWarning(ex, "Could not remove model download staging directory"); }
            }
            if (entered) _downloadGate.Release();
        }
    }

    private static async Task DownloadFileAsync(HttpClient http, Uri url, string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await stream.CopyToAsync(destination, ct).ConfigureAwait(false);
    }

    private void PublishStagedModels(string stagingDirectory)
    {
        string backupDirectory = TargetDirectory + ".previous-" + Guid.NewGuid().ToString("N");
        Directory.Move(TargetDirectory, backupDirectory);
        try
        {
            Directory.Move(stagingDirectory, TargetDirectory);
        }
        catch
        {
            Directory.Move(backupDirectory, TargetDirectory);
            throw;
        }

        // Retain a backup containing unexpected/custom files. A directory of
        // obsolete model assets alone can be removed after the verified swap.
        try
        {
            if ((File.GetAttributes(backupDirectory) & FileAttributes.ReparsePoint) == 0 &&
                Directory.EnumerateFileSystemEntries(backupDirectory).All(path =>
                PublishedFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) && File.Exists(path)))
            {
                Directory.Delete(backupDirectory, recursive: true);
            }
        }
        catch (IOException ex) { _logger.LogWarning(ex, "Could not remove previous OCR model files"); }
        catch (UnauthorizedAccessException ex) { _logger.LogWarning(ex, "Could not remove previous OCR model files"); }
    }

    private static readonly Regex YmlListItem = new(@"^\s*-\s+(.+?)\s*$", RegexOptions.Compiled);

    /// <summary>从 rec zip 的 inference.yml 提取 character_dict 生成 ppocr_keys.txt（UTF-8 无 BOM，每行一字符）。</summary>
    private bool GenerateDictFromZipYml(string zipPath, string targetPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            var ymlEntry = zip.Entries.FirstOrDefault(e =>
                e.Name.Equals("inference.yml", StringComparison.OrdinalIgnoreCase) ||
                e.Name.Equals("inference.yaml", StringComparison.OrdinalIgnoreCase))
                ?? zip.Entries.FirstOrDefault(e =>
                e.Name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase) || e.Name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase));
            if (ymlEntry == null) return false;

            var sb = new StringBuilder();
            bool inDict = false;
            bool inPostProcess = false;
            int dictionaryIndent = 0;
            using var reader = new StreamReader(ymlEntry.Open(), Encoding.UTF8);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var trimmed = line.TrimStart(' ');
                int indent = line.Length - trimmed.Length;
                if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
                if (!inDict)
                {
                    if (indent == 0) inPostProcess = trimmed == "PostProcess:";
                    if (trimmed == "character_dict:" && (indent == 0 || inPostProcess))
                    {
                        inDict = true;
                        dictionaryIndent = indent;
                    }
                    continue;
                }

                var m = YmlListItem.Match(line);
                // Paddle exports use both indentation-less and indented YAML
                // sequences. A sibling key or next section ends this dictionary.
                if (!m.Success || indent < dictionaryIndent)
                {
                    if (indent <= dictionaryIndent) break;
                    throw new InvalidDataException("Unsupported character dictionary scalar layout");
                }

                var v = m.Groups[1].Value;
                if (v.Length >= 2 && v.StartsWith('\'') && v.EndsWith('\''))
                {
                    v = v.Substring(1, v.Length - 2).Replace("''", "'", StringComparison.Ordinal);
                }
                else if (v.Length >= 2 && v.StartsWith('"') && v.EndsWith('"'))
                {
                    // Paddle's quoted scalars use JSON-compatible escaping.
                    // Decode escapes instead of copying their literal backslashes.
                    v = JsonSerializer.Deserialize<string>(v)
                        ?? throw new InvalidDataException("Null dictionary scalar");
                }
                if (v.Contains('\r') || v.Contains('\n'))
                    throw new InvalidDataException("Dictionary labels cannot contain line breaks");
                sb.Append(v).Append('\n');
            }

            var text = sb.ToString();
            if (text.Length < 10_000)
            {
                _logger.LogWarning("Generated dictionary too small ({Len} chars); refuse to write", text.Length);
                return false;
            }

            File.WriteAllText(targetPath, text, new UTF8Encoding(false));
            _logger.LogInformation("Generated ppocr_keys.txt from inference.yml: {Lines} lines", text.Count(ch => ch == '\n'));
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to generate dictionary from zip yml");
            return false;
        }
    }

    public bool VerifySha256()
    {
        try
        {
            var manifest = ModelVersionVerifier.ReadManifest(Path.Combine(TargetDirectory, "version.json"));
            return ModelVersionVerifier.VerifyAssets(TargetDirectory, manifest);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            _logger.LogWarning(ex, "Model integrity check failed");
            return false;
        }
    }
}
