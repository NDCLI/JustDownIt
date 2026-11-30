using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Tests.Milestone1;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone2;

public sealed class ZeroCpuIdleAndBatteryIntegrationTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private SqliteConnectionFactory _factory = null!;
    private DownloadRepository _repo = null!;

    public ZeroCpuIdleAndBatteryIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_EcoTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "justdownit.db");
    }

    public async Task InitializeAsync()
    {
        _factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(_factory).MigrateAsync();
        _repo = new DownloadRepository(_factory);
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

    private sealed class StubPowerProvider : ISystemPowerStatusProvider
    {
        public SystemPowerSnapshot Snapshot { get; set; } = new(false, true, 20, true);
        public event EventHandler? PowerModeChanged { add { } remove { } }
        public SystemPowerSnapshot GetPowerStatus() => Snapshot;
        public void Dispose() { }
    }

    private sealed class StubEcoQoS : IEcoQoSController
    {
        public bool IsSupported => true;
        public bool IsEcoModeEnabled { get; private set; }
        public bool SetEcoMode(bool enable)
        {
            IsEcoModeEnabled = enable;
            return true;
        }
    }

    [Fact]
    public async Task BatterySaver_CapsChunksAndStopsIdleTimerCompletelyAfterCompletion()
    {
        await using var server = await TestHttpServer.StartAsync(4 * 1024 * 1024);

        using var powerProvider = new StubPowerProvider();
        var ecoQos = new StubEcoQoS();
        var settings = new PortableSettings
        {
            DefaultMaxConnections = 16,
            BufferFlushSizeAcBytes = 1_048_576,
            BufferFlushSizeDcBytes = 4_194_304
        };

        using var ecoService = new EcoPowerService(powerProvider, ecoQos, settings);
        IDownloadProtocolHandler[] handlers = [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)];

        await using var engine = new DownloadEngine(
            _repo,
            handlers,
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            settings,
            NullLogger<DownloadEngine>.Instance,
            ecoService);

        await engine.InitializeAsync();
        Assert.False(engine.IsIdleTimerRunning);
        Assert.True(ecoQos.IsEcoModeEnabled);

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/battery.bin",
            SaveDirectory = _tempDir,
            MaxConnections = 16,
            ExpectedHashAlgo = HashAlgorithmType.Sha256,
            ExpectedHashValue = server.Sha256Hex
        });

        var sw = Stopwatch.StartNew();
        DownloadItem? completed = null;
        while (sw.ElapsedMilliseconds < 15_000)
        {
            completed = await _repo.GetByIdAsync(item.Id);
            if (completed is not null && completed.Status == DownloadStatus.Completed)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(completed);
        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.True(completed.HashVerified);

        var chunks = await _repo.GetChunksAsync(item.Id);
        var initialChunkCount = chunks.Count - (engine.GetWorkStealCount(item.Id) ?? 0);
        Assert.InRange(initialChunkCount, 1, EcoPowerService.BatterySaverMaxConnections);

        // Wait briefly for monitor loop shutdown; verify zero-CPU idle state.
        await Task.Delay(150);
        Assert.False(engine.IsIdleTimerRunning);
        Assert.Equal(0, ecoService.ActiveDownloadCount);
        Assert.True(ecoQos.IsEcoModeEnabled);
    }
}
