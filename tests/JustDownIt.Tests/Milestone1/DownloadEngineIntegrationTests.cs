using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone1;

public sealed class DownloadEngineIntegrationTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private SqliteConnectionFactory _connectionFactory = null!;
    private DownloadRepository _repository = null!;

    public DownloadEngineIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_EngineTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "justdownit.db");
    }

    public async Task InitializeAsync()
    {
        _connectionFactory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(_connectionFactory).MigrateAsync();
        _repository = new DownloadRepository(_connectionFactory);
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
        var limiter = new TokenBucketBandwidthLimiter();
        var verifier = new HashVerifier();
        IDownloadProtocolHandler[] handlers =
        [
            new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance),
            new FtpProtocolHandler(),
            new SftpProtocolHandler()
        ];

        return new DownloadEngine(
            _repository,
            handlers,
            limiter,
            verifier,
            settings ?? new PortableSettings { BaseRetryDelayMs = 50, ChunkCheckpointIntervalMs = 200 },
            NullLogger<DownloadEngine>.Instance);
    }

    private async Task<DownloadItem> WaitForTerminalStatusAsync(string downloadId, int timeoutMs = 20_000)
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

        throw new TimeoutException($"Download '{downloadId}' did not finish within {timeoutMs} ms.");
    }

    [Fact]
    public async Task MultiSegmentRangeDownload_CompletesWithMatchingSha256AndZeroIdleTimer()
    {
        await using var server = await TestHttpServer.StartAsync(4 * 1024 * 1024);
        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/multi.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 8,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var completed = await WaitForTerminalStatusAsync(item.Id);

        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.True(completed.HashVerified);
        Assert.Equal(server.Sha256Hex, completed.ActualHashValue);
        Assert.Equal(server.Payload.Length, new FileInfo(completed.FinalPath).Length);
        Assert.False(File.Exists(completed.TempPath));

        await Task.Delay(100);
        Assert.False(engine.IsIdleTimerRunning);
    }

    [Fact]
    public async Task WorkStealing_SplitsSlowestChunkAndPreservesIntegrity()
    {
        await using var server = await TestHttpServer.StartAsync(4 * 1024 * 1024);
        server.SlowRangeStartOffset = 0;
        server.SlowSliceDelayMs = 25;

        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/steal.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 4,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var completed = await WaitForTerminalStatusAsync(item.Id);

        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.True(completed.HashVerified);
        Assert.True((engine.GetWorkStealCount(item.Id) ?? 0) > 0, "Expected at least one work-steal event.");
    }

    [Fact]
    public async Task NonRangeServer_FallsBackToSingleStreamCleanly()
    {
        await using var server = await TestHttpServer.StartAsync(1024 * 1024);
        server.SupportsRanges = false;

        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/single.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 16,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var completed = await WaitForTerminalStatusAsync(item.Id);

        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.False(completed.SupportsRanges);
        Assert.True(completed.HashVerified);
        var chunks = await _repository.GetChunksAsync(item.Id);
        Assert.Single(chunks);
    }

    [Fact]
    public async Task MidDownloadDisconnect_RecoversWithExponentialBackoff()
    {
        await using var server = await TestHttpServer.StartAsync(2 * 1024 * 1024);
        server.DisconnectAfterBytes = 128 * 1024;
        server.RemainingDisconnects = 2;

        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/flaky.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 2,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var completed = await WaitForTerminalStatusAsync(item.Id);
        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.True(completed.HashVerified);
        Assert.Equal(0, server.RemainingDisconnects);
    }

    [Fact]
    public async Task PauseAndResumeAcrossNewEngineInstance_CompletesWithExactChecksum()
    {
        await using var server = await TestHttpServer.StartAsync(3 * 1024 * 1024);
        server.GlobalSliceDelayMs = 15;

        string downloadId;
        await using (var engine1 = CreateEngine(new PortableSettings
        {
            BaseRetryDelayMs = 50,
            BufferFlushSizeAcBytes = 65_536,
            ChunkCheckpointIntervalMs = 150
        }))
        {
            await engine1.InitializeAsync();
            var item = await engine1.EnqueueAsync(new DownloadRequest
            {
                Url = $"{server.BaseUrl}/resume.bin",
                SaveDirectory = _tempDir,
                MaxConnections = 4,
                ExpectedHashAlgo = HashAlgorithmType.Sha256,
                ExpectedHashValue = server.Sha256Hex
            });
            downloadId = item.Id;

            await Task.Delay(250);
            await engine1.PauseAsync(downloadId);

            var paused = await _repository.GetByIdAsync(downloadId);
            Assert.NotNull(paused);
            Assert.Equal(DownloadStatus.Paused, paused.Status);
            Assert.True(paused.DownloadedBytes > 0);
        }

        // Simulate fresh app restart with a new DownloadEngine against the same SQLite WAL DB.
        server.GlobalSliceDelayMs = 0;
        await using (var engine2 = CreateEngine())
        {
            await engine2.InitializeAsync();
            await engine2.ResumeAsync(downloadId);

            var completed = await WaitForTerminalStatusAsync(downloadId);
            Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
            Assert.True(completed.HashVerified);
            Assert.Equal(server.Sha256Hex, completed.ActualHashValue);
        }
    }

    [Fact]
    public async Task RefreshDownloadUrlAsync_SwapsExpiredUrlAndCompletes()
    {
        await using var server = await TestHttpServer.StartAsync(2 * 1024 * 1024);
        server.ReturnForbiddenOnExpiredPath = true;

        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/expired.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 4,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var failed = await WaitForTerminalStatusAsync(item.Id);
        Assert.Equal(DownloadStatus.Failed, failed.Status);

        await engine.RefreshDownloadUrlAsync(
            item.Id,
            $"{server.BaseUrl}/refreshed.bin",
            new Dictionary<string, string> { ["X-Test-Header"] = "RefreshedValue" },
            "session=fresh123");

        var completed = await WaitForTerminalStatusAsync(item.Id);
        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.True(completed.HashVerified);
        Assert.Contains(server.CapturedHeaders, h =>
            h.TryGetValue("X-Test-Header", out var hv) && hv == "RefreshedValue" &&
            h.TryGetValue("Cookie", out var cv) && cv == "session=fresh123");
    }

    [Fact]
    public async Task CustomHeadersCookiesAndBearerAuth_AreSentOnRequests()
    {
        await using var server = await TestHttpServer.StartAsync(512 * 1024);
        await using var engine = CreateEngine();
        await engine.InitializeAsync();

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/auth.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 1,
            Headers = new Dictionary<string, string> { ["X-Custom-Client"] = "JustDownIt" },
            Cookies = "auth_cookie=xyz",
            Auth = new AuthConfig(AuthType.Bearer, PasswordOrToken: "secret-jwt")
        });

        var completed = await WaitForTerminalStatusAsync(item.Id);
        Assert.True(completed.Status == DownloadStatus.Completed, $"Expected Completed, got {completed.Status}: {completed.ErrorMessage}");
        Assert.Contains(server.CapturedHeaders, h =>
            h.TryGetValue("Authorization", out var auth) && auth == "Bearer secret-jwt" &&
            h.TryGetValue("Cookie", out var cookie) && cookie == "auth_cookie=xyz" &&
            h.TryGetValue("X-Custom-Client", out var custom) && custom == "JustDownIt");
    }
}
