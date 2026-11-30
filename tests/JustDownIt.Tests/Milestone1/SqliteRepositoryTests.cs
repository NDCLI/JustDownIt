using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using JustDownIt.Core.Models;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using Microsoft.Data.Sqlite;
using Xunit;

namespace JustDownIt.Tests.Milestone1;

public sealed class SqliteRepositoryTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly SqliteConnectionFactory _factory;
    private readonly DatabaseMigrator _migrator;

    public SqliteRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_DbTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _factory = new SqliteConnectionFactory(Path.Combine(_tempDir, "justdownit.db"));
        _migrator = new DatabaseMigrator(_factory);
    }

    public async Task InitializeAsync()
    {
        await _migrator.MigrateAsync();
        await _migrator.MigrateAsync(); // verify idempotency
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task Connection_EnablesWalModeAndSeedsDefaultQueues()
    {
        await using var conn = await _factory.CreateOpenConnectionAsync();
        var journalMode = await conn.ExecuteScalarAsync<string>("PRAGMA journal_mode;");
        Assert.Equal("wal", journalMode, StringComparer.OrdinalIgnoreCase);

        var queueRepo = new QueueRepository(_factory);
        var queues = await queueRepo.GetAllAsync();
        Assert.Contains(queues, static q => q.Id == "main" && q.IsDefault);
        Assert.Contains(queues, static q => q.Id == "night");
    }

    [Fact]
    public async Task DownloadRepository_CrudChunksLogsAndSettings_WorkReliably()
    {
        var downloadRepo = new DownloadRepository(_factory);
        var settingsRepo = new SettingsRepository(_factory);

        var now = DateTimeOffset.UtcNow;
        var item = new DownloadItem
        {
            Id = "dl-1",
            Url = "https://example.com/file.zip",
            OriginalUrl = "https://example.com/file.zip",
            Filename = "file.zip",
            SaveDirectory = _tempDir,
            FinalPath = Path.Combine(_tempDir, "file.zip"),
            TempPath = Path.Combine(_tempDir, "file.zip.jdi.part"),
            Protocol = DownloadProtocol.Http,
            Status = DownloadStatus.Downloading,
            TotalBytes = 10_000,
            DownloadedBytes = 2_500,
            SupportsRanges = true,
            MaxConnections = 8,
            CreatedAt = now,
            UpdatedAt = now
        };

        await downloadRepo.UpsertAsync(item);
        var loaded = await downloadRepo.GetByIdAsync("dl-1");
        Assert.NotNull(loaded);
        Assert.Equal("file.zip", loaded.Filename);
        Assert.True(loaded.SupportsRanges);

        var chunks = new List<DownloadChunk>
        {
            new() { DownloadId = "dl-1", ChunkIndex = 0, StartOffset = 0, EndOffset = 4999, CurrentOffset = 2500, State = ChunkState.Active, UpdatedAt = now },
            new() { DownloadId = "dl-1", ChunkIndex = 1, StartOffset = 5000, EndOffset = 9999, CurrentOffset = 5000, State = ChunkState.Pending, UpdatedAt = now }
        };

        await downloadRepo.SaveChunksAsync("dl-1", chunks);
        var loadedChunks = await downloadRepo.GetChunksAsync("dl-1");
        Assert.Equal(2, loadedChunks.Count);
        Assert.Equal(2500, loadedChunks[0].CurrentOffset);

        await downloadRepo.AppendLogAsync("dl-1", "Info", "Started chunk 0");
        var logs = await downloadRepo.GetLogsAsync("dl-1");
        Assert.Single(logs);
        Assert.Equal("Started chunk 0", logs[0].Message);

        await settingsRepo.SetAsync("theme", "dark");
        Assert.Equal("dark", await settingsRepo.GetAsync("theme"));

        await downloadRepo.DeleteAsync("dl-1");
        Assert.Null(await downloadRepo.GetByIdAsync("dl-1"));
        Assert.Empty(await downloadRepo.GetChunksAsync("dl-1"));
    }

    [Fact]
    public async Task ConcurrentWalWrites_DoNotFailWithSqliteBusy()
    {
        var settingsRepo = new SettingsRepository(_factory);
        var tasks = Enumerable.Range(0, 16)
            .Select(i => settingsRepo.SetAsync($"key-{i}", $"val-{i}"))
            .ToArray();

        await Task.WhenAll(tasks);

        var all = await settingsRepo.GetAllAsync();
        Assert.Equal(16, all.Count);
    }
}
