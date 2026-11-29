using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Infrastructure.Options;

namespace QuickTranslate.Infrastructure.Security;

public class DpapiCurrentUserSecretStore : ISecretStore
{
    private const string ScopedPrefix = "translation.";
    private readonly string _storeDir;
    private readonly string _entropyFileName;
    private readonly string? _legacyStoreDir;
    private readonly ILogger<DpapiCurrentUserSecretStore> _logger;
    private readonly object _entropyLock = new();
    private byte[]? _entropy;

    public DpapiCurrentUserSecretStore(IOptions<SecretStoreOptions> opts, ILogger<DpapiCurrentUserSecretStore>? logger = null)
        : this(opts, legacyStoreDirectory: null, logger)
    {
    }

    internal DpapiCurrentUserSecretStore(IOptions<SecretStoreOptions> opts, string? legacyStoreDirectory,
        ILogger<DpapiCurrentUserSecretStore>? logger = null)
    {
        _logger = logger ?? NullLogger<DpapiCurrentUserSecretStore>.Instance;
        _storeDir = Path.GetFullPath(opts.Value.DataDirectory, AppContext.BaseDirectory);
        _entropyFileName = opts.Value.EntropyFile;
        _legacyStoreDir = legacyStoreDirectory is null ? null : Path.GetFullPath(legacyStoreDirectory);

        try
        {
            Directory.CreateDirectory(_storeDir);
            _ = GetEntropy();
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            LogStorageFailure("SECRETSTORE_INIT_FAILED", ex);
        }

        TryMigrateLegacyStore();
    }

    private byte[] GetEntropy()
    {
        lock (_entropyLock)
        {
            return _entropy ??= string.IsNullOrEmpty(_entropyFileName)
                ? []
                : LoadOrCreateEntropyFile(Path.Combine(_storeDir, _entropyFileName));
        }
    }

    private byte[] LoadOrCreateEntropyFile(string path)
    {
        if (File.Exists(path)) return File.ReadAllBytes(path);
        var entropy = RandomNumberGenerator.GetBytes(32);
        try { WriteAtomic(path, entropy, overwrite: false); }
        catch (IOException) when (File.Exists(path)) { return File.ReadAllBytes(path); }
        return entropy;
    }

    private void TryMigrateLegacyStore()
    {
        var legacy = _legacyStoreDir;
        if (legacy is null || StringComparer.OrdinalIgnoreCase.Equals(
                Path.TrimEndingDirectorySeparator(legacy), Path.TrimEndingDirectorySeparator(_storeDir)))
            return;

        try
        {
            byte[]? legacyEntropy = null;
            foreach (var source in Directory.EnumerateFiles(legacy, ScopedPrefix + "*.dpapi"))
            {
                var name = Path.GetFileName(source);
                if (!IsScopedFileName(name)) continue;
                var target = Path.Combine(_storeDir, name);
                if (File.Exists(MigrationMarker(target))) continue;

                try
                {
                    if (!File.Exists(target))
                    {
                        legacyEntropy ??= string.IsNullOrEmpty(_entropyFileName)
                            ? []
                            : File.ReadAllBytes(Path.Combine(legacy, _entropyFileName));
                        var plaintext = ProtectedData.Unprotect(File.ReadAllBytes(source), legacyEntropy, DataProtectionScope.CurrentUser);
                        try { SaveProtected(target, plaintext, overwrite: false); }
                        finally { CryptographicOperations.ZeroMemory(plaintext); }
                    }

                    File.WriteAllBytes(MigrationMarker(target), []);
                }
                catch (Exception ex) when (IsStorageFailure(ex) || ex is ArgumentException)
                {
                    LogStorageFailure("SECRETSTORE_LEGACY_ENTRY_FAILED", ex);
                }
            }
        }
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            LogStorageFailure("SECRETSTORE_LEGACY_READ_FAILED", ex);
        }
    }

    private static bool IsScopedFileName(string name)
    {
        const int HashLength = 64;
        int scopeLength = ScopedPrefix.Length + HashLength;
        if (name.Length != scopeLength + "_000000000000.dpapi".Length ||
            !name.StartsWith(ScopedPrefix, StringComparison.Ordinal))
            return false;

        var scope = name[..scopeLength];
        return scope.AsSpan(ScopedPrefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0 &&
               StringComparer.Ordinal.Equals(name, GetFileName(scope));
    }

    private static string GetFileName(string key)
    {
        var safe = string.Join("_", key.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        return $"{safe}_{hash[..12]}.dpapi";
    }

    private string FileForKey(string key) => Path.Combine(_storeDir, GetFileName(key));

    // A marker also records a deliberate clear while an old installation copy still exists.
    private static string MigrationMarker(string path) => path + ".migration-complete";

    public void Save(string key, string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { Delete(key); return; }
        var plain = Encoding.UTF8.GetBytes(value);
        try { SaveProtected(FileForKey(key), plain, overwrite: true); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void SaveProtected(string path, byte[] plaintext, bool overwrite)
    {
        Directory.CreateDirectory(_storeDir);
        var cipher = ProtectedData.Protect(plaintext, GetEntropy(), DataProtectionScope.CurrentUser);
        WriteAtomic(path, cipher, overwrite);
    }

    private void WriteAtomic(string path, byte[] content, bool overwrite)
    {
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllBytes(temp, content);
            File.Move(temp, path, overwrite);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                LogStorageFailure("SECRETSTORE_TEMP_DELETE_FAILED", ex);
            }
        }
    }

    public string? Load(string key)
    {
        var f = FileForKey(key);
        if (!File.Exists(f)) return null;
        var cipher = File.ReadAllBytes(f);
        var plain = ProtectedData.Unprotect(cipher, GetEntropy(), DataProtectionScope.CurrentUser);
        try { return Encoding.UTF8.GetString(plain); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Delete(string key)
    {
        var f = FileForKey(key);
        if (_legacyStoreDir is not null && IsScopedFileName(Path.GetFileName(f)))
        {
            Directory.CreateDirectory(_storeDir);
            File.WriteAllBytes(MigrationMarker(f), []);
        }
        if (File.Exists(f)) File.Delete(f);
    }

    public bool Exists(string key) => File.Exists(FileForKey(key));

    private static bool IsStorageFailure(Exception ex) => ex is IOException or UnauthorizedAccessException or CryptographicException;

    private void LogStorageFailure(string errorCode, Exception failure)
        => _logger.LogWarning("Credential storage operation failed [ErrorCode={ErrorCode}] [ExceptionType={ExceptionType}]",
            errorCode, failure.GetType().Name);
}
