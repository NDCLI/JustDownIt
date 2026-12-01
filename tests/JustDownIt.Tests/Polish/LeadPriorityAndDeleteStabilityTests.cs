using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class LeadPriorityAndDeleteStabilityTests : IDisposable
{
    private readonly string _tempDir;

    public LeadPriorityAndDeleteStabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_LeadDel_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void LeadFileElection_PrioritizesClosestToCompletion_AndPromotesNextWhenDone()
    {
        var t0 = DateTimeOffset.UtcNow;
        var fiveFiles = new List<(string Id, long Downloaded, long Total, DateTimeOffset Started)>
        {
            ("part1", 1_630_000_000, 5_000_000_000, t0),
            ("part2", 1_690_000_000, 5_000_000_000, t0.AddSeconds(1)),
            ("part3", 1_680_000_000, 5_000_000_000, t0.AddSeconds(2)),
            ("part4", 3_490_000_000, 5_000_000_000, t0.AddSeconds(3)), // 69.8% -> Lead!
            ("part5", 500_000_000,   5_000_000_000, t0.AddSeconds(4))
        };

        // Closest to completion (part4 @ 69.8%) gets boosted first so it finishes quickly.
        Assert.Equal("part4", DownloadEngine.SelectLeadDownloadId(fiveFiles));

        // Once part4 finishes, part2 (33.8%) & part3 (33.6%) are within 2% tie margin of part1 (32.6%) -> earliest started (part1) promoted!
        var remaining = fiveFiles.Where(static f => f.Id != "part4").ToList();
        Assert.Equal("part1", DownloadEngine.SelectLeadDownloadId(remaining));

        // Same-host secondary files stay at 2 sockets to prevent 429 throttling against the Lead File; different host gets 4.
        Assert.Equal(2, DownloadEngine.SelectSecondaryWorkerCount(DownloadPerformanceMode.Turbo, sameHostAsLead: true));
        Assert.Equal(4, DownloadEngine.SelectSecondaryWorkerCount(DownloadPerformanceMode.Turbo, sameHostAsLead: false));
        Assert.Equal(2, DownloadEngine.SelectSecondaryWorkerCount(DownloadPerformanceMode.Eco, sameHostAsLead: false));
    }

    [Fact]
    public void WorkerConcurrencyBudget_ScalesDownOn429_AndRecoversSmoothlyViaAimd()
    {
        var budget = new HttpProtocolHandler.WorkerConcurrencyBudget();
        Assert.Equal(48, budget.GetEffectiveLimit(48));

        // Hit 429 while running at 32 workers -> halves ceiling to 16.
        budget.ScaleDownOnRateLimit(currentTarget: 32, nowTickOverride: 10_000);
        Assert.Equal(16, budget.RateLimitCeiling);
        Assert.Equal(16, budget.GetEffectiveLimit(48));

        // Too early (< 10s after 429) -> does not recover yet.
        Assert.False(budget.TryRecoverIfHealthy(48, nowTickOverride: 15_000));
        Assert.Equal(16, budget.RateLimitCeiling);

        // 10s+ clean traffic -> steps up +2 to 18.
        Assert.True(budget.TryRecoverIfHealthy(48, nowTickOverride: 21_000));
        Assert.Equal(18, budget.RateLimitCeiling);

        // Next recovery requires 4s spacing.
        Assert.False(budget.TryRecoverIfHealthy(48, nowTickOverride: 23_000));
        Assert.True(budget.TryRecoverIfHealthy(48, nowTickOverride: 26_000));
        Assert.Equal(20, budget.RateLimitCeiling);
    }

    [Fact]
    public async Task PauseAllFollowedImmediatelyByDeleteWithFile_AcrossFiveActiveDownloads_DoesNotHangOrThrow()
    {
        var dbPath = Path.Combine(_tempDir, "pause_delete_stress.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();

        var repo = new DownloadRepository(factory);
        var limiter = new TokenBucketBandwidthLimiter();
        var verifier = new HashVerifier();
        var handler = new SlowStreamingHandler();
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            DefaultMaxConnections = 16,
            PerformanceMode = DownloadPerformanceMode.Turbo
        };

        await using var engine = new DownloadEngine(
            repo,
            [handler],
            limiter,
            verifier,
            settings,
            NullLogger<DownloadEngine>.Instance);

        var items = new List<DownloadItem>();
        for (var i = 0; i < 5; i++)
        {
            var item = await engine.EnqueueAsync(new DownloadRequest
            {
                Url = $"https://takeout-download-drive.usercontent.google.com/part{i + 1}.rar",
                Filename = $"part{i + 1}.rar",
                SaveDirectory = _tempDir,
                MaxConnections = 16
            });
            items.Add(item);
            await engine.StartAsync(item.Id);
        }

        // Wait until all 5 sessions are actively streaming and writing partial data.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (DateTimeOffset.UtcNow < deadline && handler.ActiveDownloads < 5)
        {
            await Task.Delay(30);
        }

        Assert.Equal(5, handler.ActiveDownloads);

        // Stress test the exact user sequence: Pause All -> immediately Delete partial files concurrently.
        var pauseTask = engine.PauseAllAsync();
        await Task.Delay(20); // Overlap delete right on the heels of PauseAll!

        foreach (var item in items)
        {
            await engine.CancelAsync(item.Id, deleteFiles: true);
            await repo.DeleteAsync(item.Id);
        }

        await pauseTask;

        var remainingInDb = await repo.GetAllAsync();
        Assert.Empty(remainingInDb);

        foreach (var item in items)
        {
            Assert.False(File.Exists(item.TempPath), $"Partial file {item.TempPath} should be deleted cleanly.");
            Assert.False(File.Exists(item.FinalPath), $"Final file {item.FinalPath} should not remain.");
        }
    }

    private sealed class SlowStreamingHandler : IDownloadProtocolHandler
    {
        private int _activeDownloads;
        public int ActiveDownloads => Volatile.Read(ref _activeDownloads);
        public DownloadProtocol Protocol => DownloadProtocol.Http;
        public bool CanHandle(Uri uri) => uri.Scheme is "http" or "https";

        public Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct) =>
            Task.FromResult(new ProbeResult(
                TotalBytes: 8 * 1024 * 1024,
                SupportsRanges: true,
                SuggestedFilename: request.Filename ?? "part.rar",
                ETag: "\"v1\"",
                LastModified: null,
                MimeType: "application/octet-stream",
                FinalUrl: request.Url,
                NegotiatedHttpVersion: "1.1"));

        public async Task DownloadAsync(DownloadTaskContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref _activeDownloads);
            try
            {
                var payload = new byte[4096];
                if (context.Coordinator.TryAcquireNextSegment(out var lease) && lease is not null)
                {
                    await using var writer = context.FileWriter.CreateBufferedWriter(
                        65_536,
                        committed => context.Coordinator.MarkFlushed(lease.ChunkIndex, committed));

                    while (!ct.IsCancellationRequested)
                    {
                        if (!context.Coordinator.TryClaimBytes(lease.ChunkIndex, payload.Length, out var accepted, out var offset, out var done))
                        {
                            break;
                        }

                        await writer.AppendAsync(offset, payload.AsMemory(0, accepted), ct);
                        context.ReportLiveBytes(accepted);
                        if (done)
                        {
                            break;
                        }

                        await Task.Delay(25, ct);
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeDownloads);
            }
        }
    }
}
