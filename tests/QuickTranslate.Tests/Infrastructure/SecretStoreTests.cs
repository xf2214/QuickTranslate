using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Options;
using QuickTranslate.Infrastructure;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Options;
using QuickTranslate.Infrastructure.Persistence;
using QuickTranslate.Infrastructure.Security;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure;

public class SecretStoreTests : IDisposable
{
    readonly string _testDir;

    public SecretStoreTests()
    {
        _testDir = Path.Combine(Path.GetTempPath(), $"qt_secrets_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_testDir);
    }

    [Theory]
    [InlineData("\"Fast\"", TranslationQuality.Balanced)]
    [InlineData("0", TranslationQuality.Balanced)]
    [InlineData("1", TranslationQuality.Balanced)]
    [InlineData("2", TranslationQuality.Best)]
    [InlineData("\"Best\"", TranslationQuality.Best)]
    public async Task Quality_LoadsLegacySettingsAndSavesCanonicalName(string value, TranslationQuality expected)
    {
        var path = Path.Combine(_testDir, "settings.json");
        await File.WriteAllTextAsync(path, $$"""{"TranslationQuality":{{value}},"TargetLanguage":"ja"}""");
        var manager = new SettingsManager(_testDir, CreateStore());
        var settings = await manager.LoadAsync();
        Assert.Equal(expected, settings.TranslationQuality);
        Assert.Equal("ja", settings.TargetLanguage);
        await manager.SaveAsync(settings);
        using var json = System.Text.Json.JsonDocument.Parse(await File.ReadAllTextAsync(path));
        Assert.Equal(expected.ToString(), json.RootElement.GetProperty("TranslationQuality").GetString());
    }

    public void Dispose()
    {
        try { Directory.Delete(_testDir, true); } catch { }
    }

    DpapiCurrentUserSecretStore CreateStore(string subDir = "store1", string entropyFile = "entropy.dat")
    {
        var opts = Options.Create(new SecretStoreOptions
        {
            DataDirectory = Path.Combine(_testDir, subDir),
            EntropyFile = entropyFile
        });
        return new DpapiCurrentUserSecretStore(opts);
    }

    [Fact]
    public async Task SettingsLoad_RepairsHistoricalCredentialQueryForInactiveEndpoint()
    {
        var settingsPath = Path.Combine(_testDir, "settings.json");
        await File.WriteAllTextAsync(settingsPath, """
            {"TranslationProvider":"QwenMt","TargetLanguage":"ja","CustomLlmModel":"inactive","CustomLlmBaseUrl":"https://test.example/v1?api-version=1&%61pi_key=test-only-value&route=alpha%2Bbeta"}
            """);
        var manager = new SettingsManager(_testDir, CreateStore());

        var settings = await manager.LoadAsync();

        Assert.True(settings.PendingEndpointConfirmation);
        Assert.True((await manager.LoadAsync()).PendingEndpointConfirmation);
        Assert.Equal("ja", settings.TargetLanguage);
        Assert.Equal("https://test.example/v1?api-version=1&route=alpha%2Bbeta", settings.CustomLlmBaseUrl);
        var file = await File.ReadAllTextAsync(settingsPath);
        Assert.DoesNotContain("test-only-value", file, StringComparison.Ordinal);
        Assert.Equal(settings.CustomLlmBaseUrl,
            System.Text.Json.JsonDocument.Parse(file).RootElement.GetProperty("CustomLlmBaseUrl").GetString());
    }

    [Fact]
    public async Task SettingsSave_DoesNotPersistCredentialQuery()
    {
        var manager = new SettingsManager(_testDir, CreateStore());
        var settings = new AppSettings
        {
            CustomLlmBaseUrl = "https://test.example/v1?api-version=1;access_token=test-only-value;route=alpha"
        };

        await manager.SaveAsync(settings);

        Assert.DoesNotContain("test-only-value", await File.ReadAllTextAsync(Path.Combine(_testDir, "settings.json")), StringComparison.Ordinal);
        Assert.Equal("https://test.example/v1?api-version=1;route=alpha", (await manager.LoadAsync()).CustomLlmBaseUrl);
    }

    [Fact]
    public async Task SettingsLoad_UsesSanitizedPreferencesWhenTheHistoricalFileIsLocked()
    {
        var path = Path.Combine(_testDir, "settings.json");
        await File.WriteAllTextAsync(path, """
            {"TargetLanguage":"ja","CustomLlmBaseUrl":"https://test.example/v1?api_key=test-only-value&api-version=1"}
            """);
        var manager = new SettingsManager(_testDir, CreateStore());

        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var settings = await manager.LoadAsync();

            Assert.Equal("ja", settings.TargetLanguage);
            Assert.Equal("https://test.example/v1?api-version=1", settings.CustomLlmBaseUrl);
        }

        await manager.LoadAsync();
        Assert.DoesNotContain("test-only-value", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public void Infrastructure_DefaultSecretStoreIsUnderUserAppData()
    {
        var appData = Substitute.For<IAppDataProvider>();
        appData.GetAppDataDirectory().Returns(_testDir);
        var services = new ServiceCollection();
        services.AddInfrastructure(new ConfigurationBuilder().Build());
        services.AddSingleton(appData);
        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<SecretStoreOptions>>().Value;

        Assert.Equal(Path.Combine(_testDir, "secrets"), options.DataDirectory);
    }

    [Fact]
    public void InstallationStoreMigration_UsesItsEntropyAndKeepsUserKeysAndClearsAuthoritative()
    {
        const string firstEndpoint = "https://first.example.test/v1";
        const string secondEndpoint = "https://second.example.test/v1";
        var legacy = CreateStore("installation");
        var legacyManager = new SettingsManager(_testDir, legacy);
        legacyManager.SetApiKey(firstEndpoint, "test-scoped-to-migrate");
        legacyManager.SetApiKey(secondEndpoint, "test-older-key");
        legacy.Save("qwen.api.key", "test-unknown-scope");
        var existing = CreateStore("user");
        new SettingsManager(_testDir, existing).SetApiKey(secondEndpoint, "test-newer-key");

        DpapiCurrentUserSecretStore Reopen() => new(Options.Create(new SecretStoreOptions
        {
            DataDirectory = Path.Combine(_testDir, "user")
        }), legacyStoreDirectory: Path.Combine(_testDir, "installation"));

        var migrated = Reopen();
        var manager = new SettingsManager(_testDir, migrated);
        Assert.Equal("test-scoped-to-migrate", manager.GetApiKey(firstEndpoint));
        Assert.Equal("test-newer-key", manager.GetApiKey(secondEndpoint));
        Assert.False(migrated.Exists("qwen.api.key"));
        Assert.True(legacy.Exists("qwen.api.key"));

        manager.SetApiKey(firstEndpoint, null);
        Assert.Null(new SettingsManager(_testDir, Reopen()).GetApiKey(firstEndpoint));
    }

    [Fact]
    public async Task SecretsDirectoryUnavailable_DoesNotPreventLoadingSettings()
    {
        var unavailable = Path.Combine(_testDir, "blocked-store");
        await File.WriteAllTextAsync(unavailable, "blocking file");
        await File.WriteAllTextAsync(Path.Combine(_testDir, "settings.json"), """
            {"TargetLanguage":"ja","CustomLlmBaseUrl":"https://test.example/v1","CustomLlmModel":"test-model"}
            """);
        var store = new DpapiCurrentUserSecretStore(Options.Create(new SecretStoreOptions { DataDirectory = unavailable }));
        var manager = new SettingsManager(_testDir, store);

        var settings = await manager.LoadAsync();

        Assert.Equal("ja", settings.TargetLanguage);
        Assert.Null(settings.ResolvedApiKey);
    }

    [Fact]
    public async Task LegacyKeyIsIgnoredEvenForThePreviouslySavedEndpoint()
    {
        var store = CreateStore();
        var manager = new SettingsManager(_testDir, store);
        var settingsPath = Path.Combine(_testDir, "settings.json");
        await File.WriteAllTextAsync(settingsPath, """
            {"TranslationProvider":"CustomOpenAi","CustomLlmBaseUrl":"https://old.example.test/v1","CustomLlmModel":"test-model"}
            """);
        store.Save("qwen.api.key", "test-only-legacy-key");

        var previous = await manager.LoadAsync();
        Assert.Null(previous.ResolvedApiKey);
        Assert.Null(manager.GetApiKey("https://old.example.test/v1"));
        Assert.Null(manager.GetApiKey("https://new.example.test/v1"));

        previous.CustomLlmBaseUrl = "https://new.example.test/v1";
        await manager.SaveAsync(previous);
        var current = await new SettingsManager(_testDir, store).LoadAsync();

        Assert.Null(current.ResolvedApiKey);
        Assert.True(store.Exists("qwen.api.key"));
    }

    [Fact]
    public async Task UndecryptableKeyDoesNotPreventLoadingOtherSettings()
    {
        var store = CreateStore();
        await File.WriteAllTextAsync(Path.Combine(_testDir, "settings.json"), """
            {"TranslationProvider":"CustomOpenAi","CustomLlmBaseUrl":"https://old.example.test/v1","CustomLlmModel":"test-model","TargetLanguage":"ja"}
            """);
        var manager = new SettingsManager(_testDir, store);
        manager.SetApiKey("https://old.example.test/v1", "test-only-key");
        var secretPath = Assert.Single(Directory.GetFiles(Path.Combine(_testDir, "store1"), "*.dpapi"));
        await File.WriteAllBytesAsync(secretPath, [1, 2, 3]);

        var settings = await manager.LoadAsync();

        Assert.Equal("ja", settings.TargetLanguage);
        Assert.Null(settings.ResolvedApiKey);

        manager.SetApiKey(settings.CustomLlmBaseUrl, "test-replacement");
        await manager.SaveAsync(settings);
        var restored = await new SettingsManager(_testDir, store).LoadAsync();
        Assert.Equal("test-replacement", restored.ResolvedApiKey);
    }

    [Fact]
    public async Task ScopedKeys_AreSeparateForEachEndpoint()
    {
        var store = CreateStore();
        const string endpoint = "https://same.example.test/v1";
        var manager = new SettingsManager(_testDir, store);
        var settings = new AppSettings { CustomLlmBaseUrl = endpoint, CustomLlmModel = "test-model" };

        manager.SetApiKey(endpoint, "test-custom-key");
        await manager.SaveAsync(settings);

        var reopened = new SettingsManager(_testDir, store);
        Assert.Equal("test-custom-key", (await reopened.LoadAsync()).ResolvedApiKey);
        Assert.Equal("test-custom-key",
            reopened.GetApiKey("https://SAME.example.test:443/v1/chat/completions/"));
        Assert.Null(reopened.GetApiKey(endpoint + "?route=other"));

        reopened.SetApiKey(endpoint, null);
        Assert.Null(reopened.GetApiKey(endpoint));
    }

    [Fact]
    public async Task PreviousCustomSettings_KeepScopedKeyAndPersistReasoningWithoutProviderSelector()
    {
        var store = CreateStore();
        var path = Path.Combine(_testDir, "settings.json");
        await File.WriteAllTextAsync(path, """
            {"TranslationProvider":"CustomOpenAi","CustomLlmBaseUrl":"https://example.test/v1","CustomLlmModel":"model"}
            """);
        store.Save("translation." + QuickTranslate.Core.Cache.TranslationCacheKey.Sha256Hex(
            "CustomOpenAi|https://example.test/v1/chat/completions"), "test-only-key");
        var manager = new SettingsManager(_testDir, store);
        var settings = await manager.LoadAsync();
        Assert.False(settings.PendingEndpointConfirmation);
        Assert.Equal("test-only-key", settings.ResolvedApiKey);
        settings.CustomLlmReasoningEffort = ReasoningEffort.XHigh;
        await manager.SaveAsync(settings);
        Assert.Equal(ReasoningEffort.XHigh, (await manager.LoadAsync()).CustomLlmReasoningEffort);
        Assert.DoesNotContain("TranslationProvider", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }

    [Fact]
    public void SaveThenLoad_SameValue()
    {
        var store = CreateStore();
        store.Save("k", "v123");
        var result = store.Load("k");
        Assert.Equal("v123", result);
    }

    [Fact]
    public void SaveEmpty_Deletes()
    {
        var store = CreateStore();
        store.Save("k", "v123");
        Assert.True(store.Exists("k"));
        store.Save("k", "");
        Assert.False(store.Exists("k"));
        Assert.Null(store.Load("k"));
    }

    [Fact]
    public void DeleteMissing_NoThrow()
    {
        var store = CreateStore();
        var ex = Record.Exception(() => store.Delete("nonexistent_key_xyz"));
        Assert.Null(ex);
    }

    [Fact]
    public void Exists_Miss_ReturnsFalse()
    {
        var store = CreateStore();
        Assert.False(store.Exists("missing_key_123"));
    }

    [Fact]
    public void Exists_Hit_True()
    {
        var store = CreateStore();
        store.Save("hit_key", "val");
        Assert.True(store.Exists("hit_key"));
    }

    [Fact]
    public void EntropyFile_Persists()
    {
        var sharedDir = "shared_store";
        var store1 = CreateStore(sharedDir);
        store1.Save("persist_key", "secret_value_456");

        var opts2 = Options.Create(new SecretStoreOptions
        {
            DataDirectory = Path.Combine(_testDir, sharedDir),
            EntropyFile = "entropy.dat"
        });
        var store2 = new DpapiCurrentUserSecretStore(opts2);
        var loaded = store2.Load("persist_key");
        Assert.Equal("secret_value_456", loaded);
    }

    [Fact]
    public void Save_NoPlaintextInFile()
    {
        var apiKey = "sk-custom-test-api-key-abc123xyz789";
        var store = CreateStore("plaintext_check");
        store.Save("qwen.api.key", apiKey);

        var storeDir = Path.Combine(_testDir, "plaintext_check");
        var dpapiFiles = Directory.GetFiles(storeDir, "*.dpapi");
        Assert.NotEmpty(dpapiFiles);

        foreach (var f in dpapiFiles)
        {
            var raw = Encoding.UTF8.GetString(File.ReadAllBytes(f));
            Assert.DoesNotContain(apiKey, raw);
        }

        var settingsDir = Path.Combine(_testDir, "settings_snap");
        Directory.CreateDirectory(settingsDir);
        var tempStoreOpts = Options.Create(new SecretStoreOptions
        {
            DataDirectory = Path.Combine(_testDir, "settings_snap_store"),
            EntropyFile = "entropy.dat"
        });
        var tempStore = new DpapiCurrentUserSecretStore(tempStoreOpts);
        var sm = new SettingsManager(settingsDir, tempStore);
        var settings = new AppSettings { CustomLlmBaseUrl = "https://example.test/v1", CustomLlmModel = "test-model" };
        sm.SetApiKey(settings.CustomLlmBaseUrl, apiKey);
        sm.SaveAsync(settings).GetAwaiter().GetResult();

        var settingsJson = File.ReadAllText(Path.Combine(settingsDir, "settings.json"));
        Assert.DoesNotContain("qwen.api.key", settingsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(apiKey, settingsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bearer", settingsJson, StringComparison.OrdinalIgnoreCase);
    }
}
