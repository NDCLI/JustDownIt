using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.CoreUpgrades;

public sealed class GroupABCoreUpgradeTests
{
    private static byte[] MakeDeterministicBytes(int length, byte seed)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)(((i * 37) + seed + (i >> 8)) & 0xFF);
        }

        return data;
    }

    private static async Task<(DownloadEngine Engine, DownloadRepository Repo, string WorkDir)> CreateEngineAsync(
        PortableSettings? settings = null,
        IHostResolverService? hostResolver = null)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "jdi-ab-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var dbPath = Path.Combine(workDir, "test.db");

        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();
        var repo = new DownloadRepository(factory);
        var cfg = settings ?? new PortableSettings
        {
            DefaultDownloadDirectory = workDir,
            DefaultMaxConnections = 4,
            BufferFlushSizeAcBytes = 65_536,
            BaseRetryDelayMs = 50,
            MaxRetries = 3,
            EnableResumeOverlapVerification = true
        };

        var siteRules = new SiteRulesService(cfg);
        var backpressure = new DiskBackpressureController(Math.Clamp(cfg.MaxWriteBufferRamMb, 16, 1024) * 1_048_576L);
        var engine = new DownloadEngine(
            repo,
            [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)],
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            cfg,
            NullLogger<DownloadEngine>.Instance,
            diskBackpressure: backpressure,
            siteRulesService: siteRules,
            hostResolver: hostResolver);

        return (engine, repo, workDir);
    }

    private static async Task<DownloadItem> WaitForTerminalAsync(DownloadRepository repo, string id, int timeoutMs = 15_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var item = await repo.GetByIdAsync(id);
            if (item is not null && item.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Canceled)
            {
                return item;
            }

            await Task.Delay(50);
        }

        var last = await repo.GetByIdAsync(id);
        throw new TimeoutException($"Timed out waiting for {id}. Last status={last?.Status}, error={last?.ErrorMessage}");
    }

    [Fact]
    public async Task ResumeOverlap64Bytes_DetectsSilentServerMutationWithoutETag_AndRestartsCleanly()
    {
        var payloadV1 = MakeDeterministicBytes(256 * 1024, seed: 11);
        var payloadV2 = MakeDeterministicBytes(256 * 1024, seed: 99);

        await using var server = await ChaosHttpLabServer.StartAsync(payloadV1);
        server.OmitETagAndLastModified = true;

        var (engine, repo, workDir) = await CreateEngineAsync();
        await using var _ = engine;

        try
        {
            // Seed a paused download that has already written the first half of V1 to disk.
            var item = await engine.EnqueueAsync(new DownloadRequest
            {
                Url = $"{server.BaseUrl}/payload.bin",
                SaveDirectory = workDir,
                Filename = "payload.bin",
                MaxConnections = 1,
                AutoStart = false
            });

            item.TotalBytes = payloadV1.Length;
            item.SupportsRanges = true;
            item.Status = DownloadStatus.Paused;
            item.DownloadedBytes = 128 * 1024;
            await repo.UpsertAsync(item);

            await File.WriteAllBytesAsync(item.TempPath, payloadV1);
            await repo.SaveChunksAsync(item.Id,
            [
                new DownloadChunk
                {
                    DownloadId = item.Id,
                    ChunkIndex = 0,
                    StartOffset = 0,
                    EndOffset = payloadV1.Length - 1,
                    CurrentOffset = 128 * 1024,
                    State = ChunkState.Pending,
                    UpdatedAt = DateTimeOffset.UtcNow
                }
            ]);

            // Silently swap server payload to V2 with identical size and NO ETag/Last-Modified.
            server.ReplacePayloadSilently(payloadV2);

            await engine.ResumeAsync(item.Id);
            var completed = await WaitForTerminalAsync(repo, item.Id);

            Assert.Equal(DownloadStatus.Completed, completed.Status);
            var actualBytes = await File.ReadAllBytesAsync(completed.FinalPath);
            Assert.Equal(payloadV2, actualBytes);

            var logs = await repo.GetLogsAsync(item.Id);
            Assert.Contains(logs, l => l.Message.Contains("overlap", StringComparison.OrdinalIgnoreCase) ||
                                       l.Message.Contains("Remote file changed", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task TargetedCorruptRangeRepair_RedownloadsOnlyDamagedRangeAndRestoresSha256()
    {
        var payload = MakeDeterministicBytes(512 * 1024, seed: 42);
        await using var server = await ChaosHttpLabServer.StartAsync(payload);

        var (engine, repo, workDir) = await CreateEngineAsync();
        await using var _ = engine;

        try
        {
            var item = await engine.EnqueueAsync(new DownloadRequest
            {
                Url = $"{server.BaseUrl}/archive.bin",
                SaveDirectory = workDir,
                Filename = "archive.bin",
                MaxConnections = 2,
                ExpectedHashAlgo = HashAlgorithmType.Sha256,
                ExpectedHashValue = server.Sha256Hex,
                AutoStart = true
            });

            var completed = await WaitForTerminalAsync(repo, item.Id);
            Assert.Equal(DownloadStatus.Completed, completed.Status);
            Assert.True(completed.HashVerified);

            // Compute 64 KB block hashes, then corrupt a single 16 KB slice in block #3.
            var expectedBlockHashes = await BlockIntegrityVerifier.ComputeBlockHashesAsync(completed.FinalPath, blockSizeBytes: 65_536);
            var bytesOnDisk = await File.ReadAllBytesAsync(completed.FinalPath);
            for (var i = 3 * 65_536; i < (3 * 65_536) + 16_384; i++)
            {
                bytesOnDisk[i] ^= 0xFF;
            }

            await File.WriteAllBytesAsync(completed.FinalPath, bytesOnDisk);

            var corruptRanges = await BlockIntegrityVerifier.FindCorruptRangesAsync(
                completed.FinalPath,
                expectedBlockHashes,
                blockSizeBytes: 65_536);

            Assert.Single(corruptRanges);
            Assert.Equal(3 * 65_536, corruptRanges[0].StartOffset);
            Assert.Equal((4 * 65_536) - 1, corruptRanges[0].EndOffset);

            server.ResetByteCounter();
            await engine.RepairRangesAsync(item.Id, corruptRanges);
            var repaired = await WaitForTerminalAsync(repo, item.Id);

            Assert.Equal(DownloadStatus.Completed, repaired.Status);
            Assert.True(repaired.HashVerified);
            Assert.Equal(payload.Length, repaired.DownloadedBytes);
            Assert.Equal(payload, await File.ReadAllBytesAsync(repaired.FinalPath));

            // Prove only the single 64 KB damaged range was fetched (far less than 512 KB total).
            Assert.True(server.TotalGetBytesServed <= 70_000, $"Expected targeted repair <= 70 KB, served {server.TotalGetBytesServed}");
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DiskBackpressureController_EnforcesRamCapAndReleasesCleanly()
    {
        var controller = new DiskBackpressureController(DiskBackpressureController.MinRamCapBytes); // 16 MB cap
        var lease1 = await controller.AcquireAsync(10 * 1024 * 1024);
        var lease2 = await controller.AcquireAsync(6 * 1024 * 1024);
        Assert.Equal(16 * 1024 * 1024, controller.InFlightBytes);

        // Next 4 MB write must wait until budget is released.
        var pendingAcquire = controller.AcquireAsync(4 * 1024 * 1024).AsTask();
        await Task.Delay(50);
        Assert.False(pendingAcquire.IsCompleted);
        Assert.True(controller.BackpressureEventCount >= 1);

        lease1.Dispose();
        var lease3 = await pendingAcquire.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(10 * 1024 * 1024, controller.InFlightBytes);

        lease2.Dispose();
        lease3.Dispose();
        Assert.Equal(0, controller.InFlightBytes);
        Assert.Equal(20 * 1024 * 1024, controller.TotalBytesFlushed);
    }

    [Fact]
    public async Task RemoteZipService_InspectsAndExtractsSingleEntryOverHttpRange()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "jdi-rzip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            byte[] zipBytes;
            var targetContent = Encoding.UTF8.GetBytes("Hello from Remote ZIP Partial Extraction! " + new string('Z', 8192));
            var bigDummy = MakeDeterministicBytes(200 * 1024, seed: 7);

            using (var ms = new MemoryStream())
            {
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var bigEntry = archive.CreateEntry("huge/dummy.bin", CompressionLevel.NoCompression);
                    await using (var s = bigEntry.Open())
                    {
                        await s.WriteAsync(bigDummy);
                    }

                    var targetEntry = archive.CreateEntry("docs/readme.txt", CompressionLevel.Optimal);
                    await using (var s = targetEntry.Open())
                    {
                        await s.WriteAsync(targetContent);
                    }
                }

                zipBytes = ms.ToArray();
            }

            await using var server = await ChaosHttpLabServer.StartAsync(zipBytes);
            using var zipService = new RemoteZipService();

            var catalog = await zipService.InspectAsync($"{server.BaseUrl}/bundle.zip");
            Assert.Equal(2, catalog.Entries.Count);

            var readme = catalog.Entries.Single(e => e.FullName == "docs/readme.txt");
            var result = await zipService.ExtractEntryAsync(catalog, readme, workDir);

            Assert.True(result.CrcVerified);
            Assert.Equal(targetContent.Length, result.BytesWritten);
            Assert.Equal(targetContent, await File.ReadAllBytesAsync(result.OutputPath));
            // Proves we did NOT download the 200 KB dummy file!
            Assert.True(server.TotalGetBytesServed < 100_000, $"Expected partial ZIP transfer < 100 KB, served {server.TotalGetBytesServed}");
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RemoteZipService_RejectsPathTraversalZipBombAndMalformedFuzzInputs()
    {
        Assert.Throws<InvalidOperationException>(() => RemoteZipService.SanitizeEntryPath("../../Windows/System32/evil.dll"));
        Assert.Throws<InvalidOperationException>(() => RemoteZipService.SanitizeEntryPath("C:/evil.exe"));
        Assert.Throws<InvalidDataException>(() => RemoteZipService.ValidateZipBombSafety(compressedSize: 1024, uncompressedSize: 600L * 1024 * 1024));

        // Fuzz-style randomized malformed buffers must never crash with unhandled IndexOutOfRangeException.
        var rng = new Random(1337);
        for (var i = 0; i < 64; i++)
        {
            var buf = new byte[rng.Next(0, 512)];
            rng.NextBytes(buf);
            _ = RemoteZipService.FindEocdOffset(buf);
            try
            {
                _ = RemoteZipService.ParseCentralDirectory(buf, buf.Length);
            }
            catch (InvalidDataException)
            {
                // Expected on malformed ZIP structures.
            }
        }
    }

    [Fact]
    public void HostResolversAndSiteRules_ParseHostsAndApplySpecificityCorrectly()
    {
        // Google Drive confirm form parsing
        var gdHtml = """<form id="download-form" action="https://drive.usercontent.google.com/download"><input type="hidden" name="id" value="ABC1234567890"><input type="hidden" name="confirm" value="t"><input type="hidden" name="uuid" value="u-999"></form>""";
        var gdUrl = HostResolverService.ParseGoogleDriveConfirmUrl(gdHtml, "ABC1234567890");
        Assert.NotNull(gdUrl);
        Assert.Contains("uuid=u-999", gdUrl, StringComparison.Ordinal);

        // MediaFire scrambled base64 URL
        var mfTarget = "https://download1234.mediafire.com/xyz/installer.zip";
        var mfHtml = $"<a id=\"downloadButton\" data-scrambled-url=\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(mfTarget))}\">Download</a>";
        Assert.Equal(mfTarget, HostResolverService.ParseMediaFireDirectUrl(mfHtml));

        // Gofile content JSON
        var gofileJson = """{"status":"ok","data":{"children":{"f1":{"type":"file","name":"pack.7z","link":"https://store1.gofile.io/download/web/f1/pack.7z"}}}}""";
        var gofile = HostResolverService.ParseGofileContentJson(gofileJson, "tok123");
        Assert.NotNull(gofile);
        Assert.Equal("https://store1.gofile.io/download/web/f1/pack.7z", gofile!.ResolvedUrl);
        Assert.Equal("accountToken=tok123", gofile.Cookies);

        // Archive.org metadata JSON
        var archiveJson = """{"files":[{"name":"item_meta.xml","source":"original","size":"500"},{"name":"movie.mkv","source":"original","size":"12345678"}]}""";
        var archive = HostResolverService.ParseArchiveOrgMetadataJson(archiveJson, "sample-id");
        Assert.NotNull(archive);
        Assert.Equal("https://archive.org/download/sample-id/movie.mkv", archive!.ResolvedUrl);

        // Per-site rules specificity: exact match beats wildcard
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = @"C:\Downloads",
            SiteRules =
            [
                new SiteRule { DomainPattern = "*.example.com", MaxConnections = 4, SequentialMode = false },
                new SiteRule
                {
                    DomainPattern = "fast.example.com",
                    MaxConnections = 2,
                    SequentialMode = true,
                    CustomHeaders = new Dictionary<string, string> { ["X-Custom"] = "SiteRuleValue" }
                }
            ]
        };

        var rulesService = new SiteRulesService(settings);
        var updated = rulesService.ApplyRule(new DownloadRequest
        {
            Url = "https://fast.example.com/video.mp4",
            SaveDirectory = @"C:\Downloads",
            MaxConnections = 16
        });

        Assert.Equal(2, updated.MaxConnections);
        Assert.True(updated.SequentialMode);
        Assert.Equal("SiteRuleValue", updated.Headers!["X-Custom"]);
    }

    [Fact]
    public async Task MultiMirrorPool_VerifiesSameBytesStripsCrossOriginSecretsAndSurvivesBadMirror()
    {
        var payload = MakeDeterministicBytes(192 * 1024, seed: 55);
        var badPayload = MakeDeterministicBytes(192 * 1024, seed: 88);

        await using var primaryServer = await ChaosHttpLabServer.StartAsync(payload);
        await using var goodMirrorServer = await ChaosHttpLabServer.StartAsync(payload);
        await using var tamperedMirrorServer = await ChaosHttpLabServer.StartAsync(badPayload);
        goodMirrorServer.RemainingFailMirrorRequests = 2; // Fails twice on /flaky-mirror then recovers (or gets dropped).

        // Verify cross-origin credential stripping directly
        var (safeHeaders, safeCookies, safeAuth) = MirrorPool.FilterCredentialsForTarget(
            new Uri(primaryServer.BaseUrl),
            new Uri(goodMirrorServer.BaseUrl),
            new Dictionary<string, string> { ["Referer"] = "https://secret.site", ["X-Trace"] = "ok" },
            "session=topsecret",
            new AuthConfig(AuthType.Bearer, PasswordOrToken: "bearer-secret"));

        Assert.Null(safeCookies);
        Assert.Null(safeAuth);
        Assert.NotNull(safeHeaders);
        Assert.False(safeHeaders!.ContainsKey("Referer"));
        Assert.Equal("ok", safeHeaders["X-Trace"]);

        var (engine, repo, workDir) = await CreateEngineAsync();
        await using var _ = engine;

        try
        {
            var item = await engine.EnqueueAsync(new DownloadRequest
            {
                Url = $"{primaryServer.BaseUrl}/multi.bin",
                SaveDirectory = workDir,
                Filename = "multi.bin",
                MaxConnections = 4,
                Cookies = "session=topsecret",
                Headers = new Dictionary<string, string> { ["Referer"] = "https://private.origin" },
                MirrorUrls =
                [
                    $"{goodMirrorServer.BaseUrl}/multi.bin",
                    $"{tamperedMirrorServer.BaseUrl}/multi.bin"
                ],
                AutoStart = true
            });

            var completed = await WaitForTerminalAsync(repo, item.Id);
            Assert.Equal(DownloadStatus.Completed, completed.Status);
            Assert.Equal(payload, await File.ReadAllBytesAsync(completed.FinalPath));

            // Confirm cross-origin mirror NEVER received Cookie or Referer!
            Assert.NotEmpty(goodMirrorServer.CapturedHeaders);
            foreach (var h in goodMirrorServer.CapturedHeaders)
            {
                Assert.False(h.ContainsKey("Cookie"), "Cross-origin mirror leaked Cookie header!");
                Assert.False(h.ContainsKey("Referer"), "Cross-origin mirror leaked Referer header!");
            }

            // Confirm tampered mirror was rejected via same_bytes.
            var logs = await repo.GetLogsAsync(item.Id);
            Assert.Contains(logs, l => l.Message.Contains("same_bytes", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task SequentialModeAndPartPreviewServer_StreamsRangeAndEnforcesSessionToken()
    {
        var payload = MakeDeterministicBytes(128 * 1024, seed: 23);
        await using var server = await ChaosHttpLabServer.StartAsync(payload);

        var (engine, repo, workDir) = await CreateEngineAsync();
        await using var _ = engine;
        await using var previewServer = new HttpPartPreviewServer(repo, engine);

        try
        {
            // Verify sequential chunk ordering in SegmentCoordinator
            var seqChunks = SegmentCoordinator.CreateInitialChunks("d1", 10 * 1024 * 1024, 4, true, sequentialMode: true);
            Assert.True(seqChunks.Count >= 2);
            Assert.Equal(0, seqChunks[0].StartOffset);

            var coord = new SegmentCoordinator { SequentialMode = true };
            coord.InitializeSegments(seqChunks);
            Assert.True(coord.TryAcquireNextSegment(out var first));
            Assert.Equal(0, first!.StartOffset);
            coord.MarkFlushed(first.ChunkIndex, 200_000);
            Assert.Equal(200_000, coord.GetContiguousDownloadedPrefixBytes());

            // End-to-end sequential download + loopback preview server range read
            var item = await engine.EnqueueAsync(new DownloadRequest
            {
                Url = $"{server.BaseUrl}/clip.mp4",
                SaveDirectory = workDir,
                Filename = "clip.mp4",
                MaxConnections = 2,
                SequentialMode = true,
                AutoStart = true
            });

            var completed = await WaitForTerminalAsync(repo, item.Id);
            Assert.Equal(DownloadStatus.Completed, completed.Status);

            var previewUrl = await previewServer.GetPreviewUrlAsync(item.Id);
            using var http = new HttpClient();

            // Valid token + Range request returns exact slice
            using var req = new HttpRequestMessage(HttpMethod.Get, previewUrl);
            req.Headers.Range = new RangeHeaderValue(100, 199);
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.PartialContent, resp.StatusCode);
            var slice = await resp.Content.ReadAsByteArrayAsync();
            Assert.Equal(payload.AsSpan(100, 100).ToArray(), slice);

            // Invalid token rejected with 403
            var forgedUrl = previewUrl.Replace("/preview/", "/preview/deadbeef", StringComparison.Ordinal);
            using var badResp = await http.GetAsync(forgedUrl);
            Assert.Equal(HttpStatusCode.Forbidden, badResp.StatusCode);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }
}
