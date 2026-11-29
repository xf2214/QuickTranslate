using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using QuickTranslate.Infrastructure.Services;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure.Services;

public sealed class ModelVersionVerifierTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "qt-model-selection-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("det.onnx")]
    [InlineData("rec.onnx")]
    [InlineData("ppocr_keys.txt")]
    public void Verify_InvalidUserAsset_SelectsVerifiedBundledModels(string invalidAsset)
    {
        string user = WriteCandidate("user");
        string bundled = WriteCandidate("bundled");
        File.WriteAllText(Path.Combine(user, invalidAsset), "corrupted");
        var verifier = CreateVerifier(user, bundled);

        verifier.Verify();

        Assert.Equal(bundled, verifier.SelectedModelsDirectory);
        Assert.True(verifier.AllSha256Matched);
        Assert.True(verifier.Sha256Match["keys"]);
    }

    [Fact]
    public void Verify_WontAssembleModelFilesFromDifferentFolders()
    {
        string user = WriteCandidate("user");
        string bundled = WriteCandidate("bundled");
        File.Delete(Path.Combine(user, "det.onnx"));
        File.Delete(Path.Combine(bundled, "rec.onnx"));
        var verifier = CreateVerifier(user, bundled);

        verifier.Verify();

        Assert.True(verifier.HasCompletedVerification);
        Assert.Null(verifier.SelectedModelsDirectory);
        Assert.False(verifier.AllSha256Matched);
    }

    [Fact]
    public void Verify_VerifiedCandidateTakesPrecedenceOverUnverifiedLegacy()
    {
        string legacy = WriteCandidate("legacy", withManifest: false);
        string bundled = WriteCandidate("bundled");
        var verifier = CreateVerifier(legacy, bundled);

        verifier.Verify();

        Assert.Equal(bundled, verifier.SelectedModelsDirectory);
    }

    [Fact]
    public void Verify_OlderUserManifestCannotOverrideBundledModelVersion()
    {
        string user = WriteCandidate("old-user-assets");
        string bundled = WriteCandidate("bundled");
        var verifier = new ModelVersionVerifier(() => [user, bundled], NullLogger.Instance,
            () => Path.Combine(bundled, "version.json"));

        verifier.Verify();

        Assert.Equal(bundled, verifier.SelectedModelsDirectory);
    }

    [Fact]
    public void Verify_DownloadedModelsCanMatchPinnedManifestWithoutTheirOwnManifest()
    {
        string user = WriteCandidate("downloaded");
        string bundle = Path.Combine(_root, "manifest-only");
        Directory.CreateDirectory(bundle);
        File.Move(Path.Combine(user, "version.json"), Path.Combine(bundle, "version.json"));
        var verifier = new ModelVersionVerifier(() => [user, bundle], NullLogger.Instance,
            () => Path.Combine(bundle, "version.json"));

        verifier.Verify();

        Assert.Equal(user, verifier.SelectedModelsDirectory);
        Assert.True(verifier.AllSha256Matched);
    }

    [Fact]
    public void Verify_CompleteLegacyModelIsUsableWhenThereIsNoVerifiedCandidate()
    {
        string legacy = WriteCandidate("legacy", withManifest: false);
        var verifier = CreateVerifier(legacy);

        verifier.Verify();

        Assert.Equal(legacy, verifier.SelectedModelsDirectory);
        Assert.False(verifier.AllSha256Matched);
        Assert.Null(verifier.LoadedVersion);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    public void Verify_InvalidManifestDoesNotBecomeAnUnverifiedLegacyCandidate(string badManifest)
    {
        string user = WriteCandidate("user");
        File.WriteAllText(Path.Combine(user, "version.json"), badManifest);
        var verifier = CreateVerifier(user);

        verifier.Verify();

        Assert.Null(verifier.SelectedModelsDirectory);
        Assert.False(verifier.AllSha256Matched);
    }

    [Fact]
    public async Task VerifyAsync_CachesTheSelectionAndStatusIsNonBlocking()
    {
        string bundled = WriteCandidate("bundled");
        int candidateDiscoveries = 0;
        var verifier = new ModelVersionVerifier(() =>
        {
            Interlocked.Increment(ref candidateDiscoveries);
            return [bundled];
        }, NullLogger.Instance);

        Assert.False(verifier.HasCompletedVerification);
        Assert.Null(verifier.SelectedModelsDirectory);
        Assert.Equal(0, candidateDiscoveries);
        var results = await Task.WhenAll(verifier.VerifyAsync(), verifier.VerifyAsync());

        Assert.All(results, result => Assert.Equal(bundled, result));
        Assert.True(verifier.HasCompletedVerification);
        Assert.Equal(1, candidateDiscoveries);
    }

    private static ModelVersionVerifier CreateVerifier(params string[] paths) =>
        new(() => paths, NullLogger.Instance);

    private string WriteCandidate(string name, bool withManifest = true)
    {
        string directory = Path.Combine(_root, name);
        Directory.CreateDirectory(directory);
        var manifest = new Dictionary<string, object> { ["schemaVersion"] = 1 };
        foreach (var (key, assetName, format) in new[]
        {
            ("det", "det", "onnx"), ("rec", "rec", "onnx"), ("keys", "ppocr_keys", "txt")
        })
        {
            string path = Path.Combine(directory, $"{assetName}.{format}");
            File.WriteAllText(path, $"{name}-{assetName}");
            manifest[key] = new { name = assetName, format, sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) };
        }
        if (withManifest)
        {
            File.WriteAllText(Path.Combine(directory, "version.json"), JsonSerializer.Serialize(manifest));
        }
        return directory;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
