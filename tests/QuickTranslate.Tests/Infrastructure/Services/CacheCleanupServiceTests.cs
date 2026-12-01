using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using QuickTranslate.Core.Abstractions;
using QuickTranslate.Core.Cache;
using QuickTranslate.Core.Geometry;
using QuickTranslate.Core.Translation;
using QuickTranslate.Infrastructure;
using QuickTranslate.Infrastructure.AppData;
using QuickTranslate.Infrastructure.Cache;
using QuickTranslate.Infrastructure.Services;
using Xunit;

namespace QuickTranslate.Tests.Infrastructure.Services;

public class CacheCleanupServiceTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _appDataDir;
    private readonly string _logDir;
    private readonly IAppDataProvider _mockProvider;
    private readonly ILogger<CacheCleanupService> _logger = NullLogger<CacheCleanupService>.Instance;

    public CacheCleanupServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"qt_cleanup_test_{Guid.NewGuid():N}");
        _appDataDir = Path.Combine(_tempRoot, "AppData");
        _logDir = Path.Combine(_tempRoot, "Logs");
        Directory.CreateDirectory(_appDataDir);
        Directory.CreateDirectory(_logDir);

        _mockProvider = Substitute.For<IAppDataProvider>();
        _mockProvider.GetAppDataDirectory().Returns(_appDataDir);
        _mockProvider.GetLogDirectory().Returns(_logDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task GetStorageSummaryAsync_CalculatesCountsAndSizesAccurately()
    {
        // Arrange: Create dummy db, logs, and temp downloads
        var dbPath = Path.Combine(_appDataDir, "translate_cache_v1.db");
        File.WriteAllBytes(dbPath, new byte[1024]);

        var log1 = Path.Combine(_logDir, "QuickTranslate-20261104.log");
        File.WriteAllBytes(log1, new byte[2048]);
        File.WriteAllBytes(Path.Combine(_logDir, "QuickTranslate-serilog-selflog.txt"), new byte[32]);

        var modelsDir = Path.Combine(_appDataDir, "models");
        Directory.CreateDirectory(modelsDir);
        var tempDownload = Path.Combine(modelsDir, "part.download");
        File.WriteAllBytes(tempDownload, new byte[512]);

        var mockL2 = Substitute.For<ITranslationL2Cache>();
        mockL2.GetCountAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(42L));

        var mockL1 = Substitute.For<ITranslationCache>();
        mockL1.Count.Returns(7);

        var service = new CacheCleanupService(_mockProvider, _logger, mockL2, mockL1);

        // Act
        var summary = await service.GetStorageSummaryAsync();

        // Assert
        Assert.Equal(7, summary.L1ItemCount);
        Assert.Equal(42, summary.L2RowCount);
        Assert.Equal(1024, summary.L2FileSizeBytes);
        Assert.Equal(1, summary.LogFileCount);
        Assert.Equal(2048 + 32, summary.LogFileSizeBytes);
        Assert.Equal(512, summary.TempFileSizeBytes);
        Assert.Equal(1024 + 2048 + 32 + 512, summary.TotalDiskBytes);
    }

    [Fact]
    public async Task CleanupAsync_DeletesLogsAndTempFiles_AndClearsCaches()
    {
        // Arrange
        var logFile = Path.Combine(_logDir, "test.log");
        File.WriteAllBytes(logFile, new byte[100]);
        var diagnosticLog = Path.Combine(_logDir, "QuickTranslate-serilog-selflog.txt");
        File.WriteAllBytes(diagnosticLog, new byte[40]);

        var modelsDir = Path.Combine(_appDataDir, "models");
        Directory.CreateDirectory(modelsDir);
        var tempFile = Path.Combine(modelsDir, "incomplete.download");
        File.WriteAllBytes(tempFile, new byte[200]);

        var mockL2 = Substitute.For<ITranslationL2Cache>();
        var mockL1 = Substitute.For<ITranslationCache>();

        var service = new CacheCleanupService(_mockProvider, _logger, mockL2, mockL1);

        // Act
        var result = await service.CleanupAsync();

        // Assert
        mockL1.Received(1).Clear();
        await mockL2.Received(1).ClearAllAsync(Arg.Any<CancellationToken>());

        Assert.False(File.Exists(logFile));
        Assert.False(File.Exists(diagnosticLog));
        Assert.False(File.Exists(tempFile));
        Assert.Equal(2, result.LogsDeleted);
        Assert.Equal(1, result.TempFilesDeleted);
        Assert.True(result.L2Cleared);
        Assert.True(result.FreedBytes >= 300);
    }

    [Fact]
    public async Task SqliteTranslationCache_ClearAllAsync_EmptiesRowsAndResetsCount()
    {
        var dbPath = Path.Combine(_appDataDir, "test_cache.db");
        var cacheLogger = NullLogger<SqliteTranslationCache>.Instance;

        using var cache = new SqliteTranslationCache(dbPath, 100, cacheLogger);

        var dummyResult = new TranslationResult(
            NormalizedKey: "en|zh-CN|0|hello",
            SourceText: "hello",
            TargetText: "你好",
            TargetLanguage: "zh-CN",
            FromCache: false);

        await cache.AddAsync("en|zh-CN|0|hello", dummyResult);
        var countBefore = await cache.GetCountAsync();
        Assert.Equal(1, countBefore);

        await cache.ClearAllAsync();

        var countAfter = await cache.GetCountAsync();
        Assert.Equal(0, countAfter);

        var retrieved = await cache.TryGetAsync("en|zh-CN|0|hello");
        Assert.Null(retrieved);
    }

    [Fact]
    public async Task CleanupAsync_WhenSqliteDeleteFails_ReportsThatTranslationsRemain()
    {
        var path = Path.Combine(_appDataDir, "translate_cache_v1.db");
        using var cache = new SqliteTranslationCache(path, 100, NullLogger<SqliteTranslationCache>.Instance);
        await cache.AddAsync("auto|zh|1|sample", new TranslationResult("auto|zh|1|sample", "sample", "示例"));
        using var external = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString());
        external.Open();
        using var command = external.CreateCommand();
        command.CommandText = "CREATE TRIGGER block_clear BEFORE DELETE ON translation_cache BEGIN SELECT RAISE(ABORT, 'write refused'); END;";
        command.ExecuteNonQuery();
        var service = new CacheCleanupService(_mockProvider, _logger, cache);

        var result = await service.CleanupAsync();

        Assert.False(result.L2Cleared);
        Assert.Equal(1, await cache.GetCountAsync());
    }

    [Fact]
    public async Task CleanupAsync_RemovesSyntheticTextFromDatabaseAndWalWhileCacheIsOpen()
    {
        const string databaseMarker = "QT_SYNTHETIC_SOURCE_IN_DATABASE";
        const string walMarker = "QT_SYNTHETIC_SOURCE_IN_WAL";
        var path = Path.Combine(_appDataDir, "translate_cache_v1.db");
        using var cache = new SqliteTranslationCache(path, 100, NullLogger<SqliteTranslationCache>.Instance);
        await cache.AddAsync("database-key", new TranslationResult("database-key", databaseMarker, "target", "zh"));
        using (var connection = OpenPrivateConnection(path))
        using (var checkpoint = connection.CreateCommand())
        {
            checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            Assert.Equal(0L, checkpoint.ExecuteScalar());
        }
        await cache.AddAsync("wal-key", new TranslationResult("wal-key", walMarker, "target", "zh"));
        Assert.Contains(databaseMarker, ReadCacheFile(path), StringComparison.Ordinal);
        Assert.Contains(walMarker, ReadCacheFile(path + "-wal"), StringComparison.Ordinal);
        var service = new CacheCleanupService(_mockProvider, _logger, cache);

        var result = await service.CleanupAsync();

        Assert.True(result.L2Cleared);
        Assert.Equal(0, await cache.GetCountAsync());
        Assert.DoesNotContain(databaseMarker, ReadCacheFile(path), StringComparison.Ordinal);
        Assert.Equal(string.Empty, ReadCacheFile(path + "-wal"));
    }

    [Fact]
    public async Task CleanupAsync_WhenWalReaderBlocksTruncation_ReportsFailureAndCanRetryAnEmptyCache()
    {
        const string marker = "QT_SYNTHETIC_SOURCE_PINNED_IN_WAL";
        var path = Path.Combine(_appDataDir, "translate_cache_v1.db");
        using var cache = new SqliteTranslationCache(path, 100, NullLogger<SqliteTranslationCache>.Instance);
        await cache.AddAsync("key", new TranslationResult("key", marker, "target", "zh"));
        var service = new CacheCleanupService(_mockProvider, _logger, cache);

        using (var external = OpenPrivateConnection(path))
        using (var snapshot = external.BeginTransaction(deferred: true))
        using (var command = external.CreateCommand())
        {
            command.Transaction = snapshot;
            command.CommandText = "SELECT COUNT(*) FROM translation_cache;";
            Assert.Equal(1L, command.ExecuteScalar());

            var result = await service.CleanupAsync();

            Assert.False(result.L2Cleared);
            Assert.Equal(0, await cache.GetCountAsync());
            Assert.Equal(1L, command.ExecuteScalar());
            Assert.Contains(marker, ReadCacheFile(path + "-wal"), StringComparison.Ordinal);
        }

        var retried = await service.CleanupAsync();

        Assert.True(retried.L2Cleared);
        Assert.Equal(0, await cache.GetCountAsync());
        Assert.Equal(string.Empty, ReadCacheFile(path + "-wal"));
        await cache.AddAsync("new-key", new TranslationResult("new-key", "new-text", "target", "zh"));
        Assert.Equal(1, await cache.GetCountAsync());
    }

    private static SqliteConnection OpenPrivateConnection(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Pooling = false,
            Cache = SqliteCacheMode.Private
        }.ToString());
        connection.Open();
        return connection;
    }

    private static string ReadCacheFile(string path)
    {
        if (!File.Exists(path)) return string.Empty;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return reader.ReadToEnd();
    }

    [Fact]
    public async Task Infrastructure_CacheManagementIsAvailableEvenWhenCacheCannotBeOpened()
    {
        var services = new ServiceCollection();
        services.AddInfrastructure(new ConfigurationBuilder().Build());
        services.AddSingleton(_mockProvider);
        services.AddSingleton<ITranslationL2Cache>(_ => throw new IOException("simulated cache open failure"));
        using var provider = services.BuildServiceProvider();

        var service = provider.GetRequiredService<ICacheCleanupService>();

        Assert.False((await service.CleanupAsync()).L2Cleared);
    }
}
