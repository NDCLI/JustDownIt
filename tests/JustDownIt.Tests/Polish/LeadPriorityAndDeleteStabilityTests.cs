using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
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
    public void WorkerConcurrencyBudget_SlowStartsSmoothly_LocksStrictHostCap_AndRecoversCdnAimd()
    {
        var budget = new HttpProtocolHandler.WorkerConcurrencyBudget();

        // Starts gently at 1 connection (guarantees zero race on Fshare Free limit_conn=1).
        Assert.Equal(1, budget.GetEffectiveLimit(48));

        // Healthy responses double the slow-start window rapidly (1 -> 2 -> 4 -> 8 -> 16 -> 32 -> 48).
        long t = 1_000;
        budget.BeginHealthyStream(t);
        Assert.Equal(2, budget.GetEffectiveLimit(48));

        t += 50;
        budget.BeginHealthyStream(t);
        Assert.Equal(4, budget.GetEffectiveLimit(48));

        t += 50;
        budget.BeginHealthyStream(t);
        budget.BeginHealthyStream(t);
        Assert.Equal(8, budget.GetEffectiveLimit(48));

        t += 50;
        for (var i = 0; i < 4; i++) budget.BeginHealthyStream(t);
        Assert.Equal(16, budget.GetEffectiveLimit(48));

        t += 50;
        for (var i = 0; i < 8; i++) budget.BeginHealthyStream(t);
        Assert.Equal(32, budget.GetEffectiveLimit(48));

        t += 50;
        for (var i = 0; i < 16; i++) budget.BeginHealthyStream(t);
        Assert.Equal(48, budget.GetEffectiveLimit(48));

        // Hit transient 429 on CDN while at 32 workers -> halves ceiling to 16.
        budget.ScaleDownOnRateLimit(currentTarget: 32, nowTickOverride: 10_000);
        Assert.Equal(16, budget.RateLimitCeiling);
        Assert.Equal(16, budget.GetEffectiveLimit(48));

        // Too early (< 10s after 429) -> does not recover yet.
        Assert.False(budget.TryRecoverIfHealthy(48, nowTickOverride: 15_000));
        Assert.Equal(16, budget.RateLimitCeiling);

        // 10s+ clean traffic -> steps up +2 to 18.
        Assert.True(budget.TryRecoverIfHealthy(48, nowTickOverride: 21_000));
        Assert.Equal(18, budget.RateLimitCeiling);

        // Strict host ceiling lock (e.g. Fshare limit_conn = 2) holds steady without sawtooth AIMD re-probing.
        budget.LockHostCeiling(2, nowTickOverride: 30_000);
        Assert.True(budget.IsHostCapped);
        Assert.Equal(2, budget.GetEffectiveLimit(48));
        Assert.False(budget.TryRecoverIfHealthy(48, nowTickOverride: 60_000));
    }

    [Theory]
    [InlineData(1, 503)] // Fshare Free exact scenario: strict limit_conn = 1 returning 503
    [InlineData(2, 503)] // Nginx limit_conn = 2 returning 503
    [InlineData(2, 403)] // Strict anti-leech WAF rejecting excess parallel sockets with 403
    public async Task HttpProtocolHandler_FshareStrictLimitConnServer_AutoCapsAndCompletesWithoutFailing(int maxConnAllowed, int rejectionStatusCode)
    {
        // Spin up a real local TCP HTTP/1.1 server enforcing strict limit_conn (1 or 2, just like Fshare).
        var payload = new byte[2 * 1024 * 1024]; // 2 MB
        RandomNumberGenerator.Fill(payload);
        var expectedHash = Convert.ToHexString(SHA256.HashData(payload));

        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var serverCts = new CancellationTokenSource();
        var activeStreams = 0;
        var rejectionCount = 0;

        var serverTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync(serverCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using var c = client;
                    await using var stream = c.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                    while (!serverCts.IsCancellationRequested)
                    {
                        var requestLine = await reader.ReadLineAsync(serverCts.Token);
                        if (string.IsNullOrWhiteSpace(requestLine))
                        {
                            break;
                        }

                        var method = requestLine.Split(' ')[0];
                        long rangeStart = 0;
                        long rangeEnd = payload.Length - 1;
                        var isRange = false;

                        while (true)
                        {
                            var headerLine = await reader.ReadLineAsync(serverCts.Token);
                            if (string.IsNullOrEmpty(headerLine))
                            {
                                break;
                            }

                            if (headerLine.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                            {
                                var spec = headerLine.Split('=', 2)[1].Trim();
                                var parts = spec.Split('-', 2);
                                rangeStart = long.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
                                rangeEnd = string.IsNullOrWhiteSpace(parts[1])
                                    ? payload.Length - 1
                                    : long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture);
                                isRange = true;
                            }
                        }

                        if (string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase))
                        {
                            var headResp = $"HTTP/1.1 200 OK\r\nContent-Length: {payload.Length}\r\nAccept-Ranges: bytes\r\nConnection: keep-alive\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(headResp), serverCts.Token);
                            continue;
                        }

                        var currentActive = Interlocked.Increment(ref activeStreams);
                        try
                        {
                            if (currentActive > maxConnAllowed)
                            {
                                Interlocked.Increment(ref rejectionCount);
                                var rejectResp = $"HTTP/1.1 {rejectionStatusCode} Limit Exceeded\r\nContent-Length: 0\r\nConnection: close\r\n\r\n";
                                await stream.WriteAsync(Encoding.ASCII.GetBytes(rejectResp), serverCts.Token);
                                break;
                            }

                            var len = (int)(rangeEnd - rangeStart + 1);
                            var headers = isRange
                                ? $"HTTP/1.1 206 Partial Content\r\nContent-Range: bytes {rangeStart}-{rangeEnd}/{payload.Length}\r\nContent-Length: {len}\r\nAccept-Ranges: bytes\r\nConnection: keep-alive\r\n\r\n"
                                : $"HTTP/1.1 200 OK\r\nContent-Length: {len}\r\nAccept-Ranges: bytes\r\nConnection: keep-alive\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(headers), serverCts.Token);

                            // Stream in small slices with slight pacing so concurrent limit_conn is genuinely exercised.
                            var offset = (int)rangeStart;
                            var remaining = len;
                            while (remaining > 0)
                            {
                                var slice = Math.Min(remaining, 32_768);
                                await stream.WriteAsync(payload.AsMemory(offset, slice), serverCts.Token);
                                offset += slice;
                                remaining -= slice;
                                await Task.Delay(5, serverCts.Token);
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref activeStreams);
                        }
                    }
                }, CancellationToken.None);
            }
        }, CancellationToken.None);

        try
        {
            var outFile = Path.Combine(_tempDir, $"fshare_c{maxConnAllowed}_{rejectionStatusCode}.bin");
            var item = new DownloadItem
            {
                Id = $"dl-fshare-c{maxConnAllowed}-{rejectionStatusCode}",
                Url = $"http://127.0.0.1:{port}/dl/test.zip",
                OriginalUrl = $"http://127.0.0.1:{port}/dl/test.zip",
                Filename = $"fshare_c{maxConnAllowed}_{rejectionStatusCode}.bin",
                SaveDirectory = _tempDir,
                FinalPath = outFile,
                TempPath = outFile + ".jdi.part",
                TotalBytes = payload.Length,
                SupportsRanges = true,
                MaxConnections = 16
            };

            var coordinator = new SegmentCoordinator();
            // Create 8 chunks while requesting Turbo (48 target) against a strict limit_conn=2 server!
            coordinator.InitializeSegments(SegmentCoordinator.CreateInitialChunks(item.Id, payload.Length, 8, supportsRanges: true));

            using var handler = new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance);
            await using var writer = new ZeroMergeFileWriter(item.TempPath, payload.Length);
            var ctx = new DownloadTaskContext(
                item: item,
                coordinator: coordinator,
                fileWriter: writer,
                bandwidthLimiter: new TokenBucketBandwidthLimiter(),
                effectiveMaxConnections: 48,
                bufferFlushSizeBytes: 262_144,
                maxRetries: 3,
                baseRetryDelayMs: 50,
                urlProvider: () => item.Url,
                headersProvider: () => null,
                cookiesProvider: () => null,
                authProvider: () => null,
                proxyProvider: () => null,
                liveBytesCallback: static _ => { },
                logCallback: static (_, _) => Task.CompletedTask,
                performanceMode: DownloadPerformanceMode.Turbo,
                targetWorkerCountProvider: static () => 48);

            await handler.DownloadAsync(ctx, CancellationToken.None);

            Assert.True(coordinator.AreAllCompleted());
            Assert.Equal(payload.Length, coordinator.GetDownloadedBytes());
            Assert.True(rejectionCount > 0, "Expected server to reject excess probes so auto-capping was genuinely tested.");

            await writer.DisposeAsync();
            var actualHash = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(item.TempPath)));
            Assert.Equal(expectedHash, actualHash);
        }
        finally
        {
            await serverCts.CancelAsync();
            listener.Stop();
            try { await serverTask; } catch { }
        }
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
