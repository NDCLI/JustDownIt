using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Tests.Milestone1;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone7;

public sealed class StressAndCrashRecoveryAuditTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private SqliteConnectionFactory _factory = null!;
    private DownloadRepository _repository = null!;

    public StressAndCrashRecoveryAuditTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_AuditTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "justdownit.db");
    }

    public async Task InitializeAsync()
    {
        _factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(_factory).MigrateAsync();
        _repository = new DownloadRepository(_factory);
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

    private DownloadEngine CreateEngine(PortableSettings? settings = null)
    {
        IDownloadProtocolHandler[] handlers =
        [
            new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance),
            new FtpProtocolHandler(),
            new SftpProtocolHandler()
        ];

        return new DownloadEngine(
            _repository,
            handlers,
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            settings ?? new PortableSettings { BaseRetryDelayMs = 40, ChunkCheckpointIntervalMs = 100 },
            NullLogger<DownloadEngine>.Instance);
    }

    private async Task<DownloadItem> WaitForTerminalAsync(string downloadId, int timeoutMs = 30_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var item = await _repository.GetByIdAsync(downloadId);
            if (item is not null &&
                item.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Canceled)
            {
                return item;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Download '{downloadId}' timed out after {timeoutMs} ms.");
    }

    [Fact]
    public async Task ThirtyTwoThreadWorkStealingStress_CompletesByteExactWithZeroIdleTimer()
    {
        await using var server = await TestHttpServer.StartAsync(20 * 1024 * 1024);
        server.SlowRangeStartOffset = 0;
        server.SlowSliceDelayMs = 15;

        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/stress32.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 32,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var completed = await WaitForTerminalAsync(item.Id);

        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.True(completed.HashVerified);
        Assert.Equal(server.Sha256Hex, completed.ActualHashValue);
        Assert.True((engine.GetWorkStealCount(item.Id) ?? 0) > 0, "Expected work-stealing under 32 threads.");
        Assert.False(File.Exists(completed.TempPath));

        await Task.Delay(150);
        Assert.False(engine.IsIdleTimerRunning);
    }

    [Fact]
    public async Task ThirtyTwoThreadCrashRecovery_ResumesFromSqliteWalToExactSha256()
    {
        await using var server = await TestHttpServer.StartAsync(20 * 1024 * 1024);
        server.GlobalSliceDelayMs = 8;

        string downloadId;
        await using (var engine1 = CreateEngine(new PortableSettings
        {
            BaseRetryDelayMs = 40,
            BufferFlushSizeAcBytes = 65_536,
            ChunkCheckpointIntervalMs = 100
        }))
        {
            await engine1.InitializeAsync();
            var item = await engine1.EnqueueAsync(new DownloadRequest
            {
                Url = $"{server.BaseUrl}/crash32.bin",
                SaveDirectory = _tempDir,
                MaxConnections = 32,
                ExpectedHashAlgo = HashAlgorithmType.Sha256,
                ExpectedHashValue = server.Sha256Hex
            });
            downloadId = item.Id;

            await Task.Delay(300);
            // Dispose engine1 abruptly while 32 workers are active (simulates shutdown/crash).
        }

        var persisted = await _repository.GetByIdAsync(downloadId);
        Assert.NotNull(persisted);
        var chunks = await _repository.GetChunksAsync(downloadId);
        Assert.InRange(chunks.Count, 32, 64);

        server.GlobalSliceDelayMs = 0;
        await using (var engine2 = CreateEngine())
        {
            await engine2.InitializeAsync();
            await engine2.ResumeAsync(downloadId);

            var completed = await WaitForTerminalAsync(downloadId);
            Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
            Assert.True(completed.HashVerified);
            Assert.Equal(server.Sha256Hex, completed.ActualHashValue);
        }
    }

    [Fact]
    public async Task PrematureCleanEof_TriggersRetryAndCompletesByteExact()
    {
        await using var server = await TestHttpServer.StartAsync(2 * 1024 * 1024);
        server.PrematureEofAfterBytes = 128 * 1024;
        server.RemainingPrematureEofs = 2;

        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/eof.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 2,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var completed = await WaitForTerminalAsync(item.Id);

        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.True(completed.HashVerified);
        Assert.Equal(0, server.RemainingPrematureEofs);
    }

    [Fact]
    public async Task MissingPartFileOnResume_RecoversCleanlyWithoutCorruption()
    {
        await using var server = await TestHttpServer.StartAsync(2 * 1024 * 1024);
        server.GlobalSliceDelayMs = 20;

        await using var engine = CreateEngine(new PortableSettings
        {
            BaseRetryDelayMs = 40,
            BufferFlushSizeAcBytes = 65_536,
            ChunkCheckpointIntervalMs = 100
        });
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/missing-part.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 4,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        await Task.Delay(200);
        await engine.PauseAsync(item.Id);

        if (File.Exists(item.TempPath))
        {
            File.Delete(item.TempPath);
        }

        server.GlobalSliceDelayMs = 0;
        await engine.ResumeAsync(item.Id);

        var completed = await WaitForTerminalAsync(item.Id);
        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.True(completed.HashVerified);
    }
}
