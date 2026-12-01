using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Core.Security;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Desktop.Services;
using JustDownIt.WebApi;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class P0SecurityAndReliabilityTests : IDisposable
{
    private readonly string _tempDir;

    public P0SecurityAndReliabilityTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_P0_" + Guid.NewGuid().ToString("N"));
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
                // Best-effort temp cleanup.
            }
        }
    }

    [Fact]
    public async Task SingleInstanceGuard_BlocksSecondInstanceAndSignalsPrimaryWindowActivation()
    {
        var key = "Local\\JustDownIt_Test_" + Guid.NewGuid().ToString("N");
        var activated = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        using (var primary = new SingleInstanceGuard(key))
        {
            Assert.True(primary.IsPrimaryInstance);
            primary.ActivationRequested += (_, _) => activated.TrySetResult(true);

            using (var secondary = new SingleInstanceGuard(key))
            {
                Assert.False(secondary.IsPrimaryInstance);
                Assert.True(secondary.SignalExistingInstance());
            }

            var signaled = await activated.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(signaled);
        }

        // After primary disposes, a fresh instance acquires ownership cleanly.
        using var nextPrimary = new SingleInstanceGuard(key);
        Assert.True(nextPrimary.IsPrimaryInstance);
    }

    [Fact]
    public void HttpProtocolHandler_TryAttachIfRangeHeader_PrefersStrongETagAndFallsBackFromWeakETag()
    {
        using var reqStrong = new HttpRequestMessage(HttpMethod.Get, "https://example.com/file.bin");
        Assert.True(HttpProtocolHandler.TryAttachIfRangeHeader(reqStrong, "\"etag-v1\"", "Wed, 21 Oct 2015 07:28:00 GMT"));
        Assert.Equal("\"etag-v1\"", reqStrong.Headers.IfRange?.EntityTag?.ToString());

        using var reqWeak = new HttpRequestMessage(HttpMethod.Get, "https://example.com/file.bin");
        Assert.True(HttpProtocolHandler.TryAttachIfRangeHeader(reqWeak, "W/\"weak-etag\"", "Wed, 21 Oct 2015 07:28:00 GMT"));
        Assert.Null(reqWeak.Headers.IfRange?.EntityTag);
        Assert.NotNull(reqWeak.Headers.IfRange?.Date);

        using var reqNone = new HttpRequestMessage(HttpMethod.Get, "https://example.com/file.bin");
        Assert.False(HttpProtocolHandler.TryAttachIfRangeHeader(reqNone, "W/\"only-weak\"", null));
        Assert.Null(reqNone.Headers.IfRange);
    }

    [Fact]
    public async Task DownloadEngine_ResumingWhenRemoteFileChanged_DetectsIfRangeMismatchAndRestartsCleanly()
    {
        var v1Payload = Encoding.ASCII.GetBytes(new string('A', 65_536));
        var v2Payload = Encoding.ASCII.GetBytes(new string('B', 49_152));
        var activePayload = v2Payload;
        var activeEtag = "\"v2-etag\"";
        var observedIfRanges = new List<string>();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();

        app.MapMethods("/archive.bin", ["HEAD", "GET"], async ctx =>
        {
            ctx.Response.Headers.AcceptRanges = "bytes";
            ctx.Response.Headers.ETag = activeEtag;

            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.ContentLength = activePayload.Length;
                return;
            }

            var ifRange = ctx.Request.Headers.IfRange.ToString();
            if (!string.IsNullOrWhiteSpace(ifRange))
            {
                lock (observedIfRanges)
                {
                    observedIfRanges.Add(ifRange);
                }
            }

            var rangeHeader = ctx.Request.Headers.Range.ToString();
            var ifRangeMatches = string.IsNullOrWhiteSpace(ifRange) ||
                                 string.Equals(ifRange, activeEtag, StringComparison.Ordinal);

            if (!string.IsNullOrWhiteSpace(rangeHeader) && ifRangeMatches && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var parts = rangeHeader["bytes=".Length..].Split('-', 2);
                var start = int.Parse(parts[0], System.Globalization.CultureInfo.InvariantCulture);
                var end = parts.Length > 1 && !string.IsNullOrEmpty(parts[1])
                    ? Math.Min(int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), activePayload.Length - 1)
                    : activePayload.Length - 1;
                var len = end - start + 1;

                ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
                ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{activePayload.Length}";
                ctx.Response.ContentLength = len;
                await ctx.Response.Body.WriteAsync(activePayload.AsMemory(start, len));
                return;
            }

            // RFC 9110 §13.1.5: mismatched If-Range MUST return 200 OK with full fresh representation.
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentLength = activePayload.Length;
            await ctx.Response.Body.WriteAsync(activePayload);
        });

        await app.StartAsync();
        var baseUrl = app.Urls.First();

        var dbPath = Path.Combine(_tempDir, "ifrange.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();
        var repo = new DownloadRepository(factory);

        using var httpHandler = new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance);
        await using var engine = new DownloadEngine(
            repo,
            [httpHandler],
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir, DefaultMaxConnections = 2 },
            NullLogger<DownloadEngine>.Instance);

        // Pre-seed a paused download that previously downloaded half of v1Payload with ETag "v1-etag".
        var finalPath = Path.Combine(_tempDir, "archive.bin");
        var tempPath = finalPath + ".jdi.part";
        await File.WriteAllBytesAsync(tempPath, v1Payload);

        var now = DateTimeOffset.UtcNow;
        var item = new DownloadItem
        {
            Id = "dl-stale-resume",
            Url = $"{baseUrl}/archive.bin",
            OriginalUrl = $"{baseUrl}/archive.bin",
            Filename = "archive.bin",
            SaveDirectory = _tempDir,
            FinalPath = finalPath,
            TempPath = tempPath,
            Protocol = DownloadProtocol.Http,
            Status = DownloadStatus.Paused,
            TotalBytes = v1Payload.Length,
            DownloadedBytes = 32_768,
            SupportsRanges = true,
            ETag = "\"v1-etag\"",
            MaxConnections = 2,
            CreatedAt = now,
            UpdatedAt = now
        };
        await repo.UpsertAsync(item);
        await repo.SaveChunksAsync(item.Id,
        [
            new DownloadChunk
            {
                DownloadId = item.Id,
                ChunkIndex = 0,
                StartOffset = 0,
                EndOffset = 32_767,
                CurrentOffset = 32_768,
                State = ChunkState.Completed,
                UpdatedAt = now
            },
            new DownloadChunk
            {
                DownloadId = item.Id,
                ChunkIndex = 1,
                StartOffset = 32_768,
                EndOffset = v1Payload.Length - 1,
                CurrentOffset = 32_768,
                State = ChunkState.Pending,
                UpdatedAt = now
            }
        ]);

        await engine.ResumeAsync(item.Id);

        // Wait for clean restart + completion.
        DownloadItem? completed = null;
        for (var i = 0; i < 100; i++)
        {
            completed = await repo.GetByIdAsync(item.Id);
            if (completed?.Status is DownloadStatus.Completed or DownloadStatus.Failed)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(completed);
        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.Equal(v2Payload.Length, completed.TotalBytes);
        Assert.Equal(activeEtag, completed.ETag);
        Assert.Contains("\"v1-etag\"", observedIfRanges);

        var savedBytes = await File.ReadAllBytesAsync(completed.FinalPath);
        Assert.Equal(v2Payload, savedBytes);
    }

    [Fact]
    public async Task SecretProtector_EncryptsSettingsApiKeyAndSqliteCredentialsAtRest_WhileRemainingBackwardCompatible()
    {
        const string secretValue = "super-secret-token-12345";
        var protectedVal = SecretProtector.Protect(secretValue);
        Assert.NotNull(protectedVal);
        Assert.True(SecretProtector.IsProtected(protectedVal));
        Assert.NotEqual(secretValue, protectedVal);
        Assert.Equal(protectedVal, SecretProtector.Protect(protectedVal)); // Idempotent
        Assert.Equal(secretValue, SecretProtector.Unprotect(protectedVal));
        Assert.Equal("legacy-plaintext", SecretProtector.Unprotect("legacy-plaintext"));
        Assert.Null(SecretProtector.Unprotect("dpapi:v1:not-valid-base64!!!"));

        // PortableSettingsStore encrypts RemoteWebApiKey in config.json without mutating live object.
        var configPath = Path.Combine(_tempDir, "config.json");
        var store = new PortableSettingsStore(configPath);
        var settings = new PortableSettings { RemoteWebApiKey = "raw-lan-api-key-9876" };
        await store.SaveAsync(settings);

        Assert.Equal("raw-lan-api-key-9876", settings.RemoteWebApiKey);
        var rawJson = await File.ReadAllTextAsync(configPath);
        Assert.DoesNotContain("raw-lan-api-key-9876", rawJson, StringComparison.Ordinal);
        Assert.Contains("dpapi:v1:", rawJson, StringComparison.Ordinal);

        var reloadedSettings = await store.LoadAsync();
        Assert.Equal("raw-lan-api-key-9876", reloadedSettings.RemoteWebApiKey);

        // DownloadRepository encrypts auth_payload, cookies_json, proxy_json in SQLite without mutating caller item.
        var dbPath = Path.Combine(_tempDir, "secrets.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();
        var repo = new DownloadRepository(factory);

        var now = DateTimeOffset.UtcNow;
        var item = new DownloadItem
        {
            Id = "dl-sec-1",
            Url = "https://example.com/private.zip",
            OriginalUrl = "https://example.com/private.zip",
            Filename = "private.zip",
            SaveDirectory = _tempDir,
            FinalPath = Path.Combine(_tempDir, "private.zip"),
            TempPath = Path.Combine(_tempDir, "private.zip.jdi.part"),
            AuthType = AuthType.Bearer,
            AuthPayload = "{\"PasswordOrToken\":\"bearer-secret-xyz\"}",
            CookiesJson = "session_id=topsecretcookie",
            ProxyJson = "{\"Host\":\"127.0.0.1\",\"Password\":\"proxy-pass\"}",
            CreatedAt = now,
            UpdatedAt = now
        };

        await repo.UpsertAsync(item);
        Assert.Equal("{\"PasswordOrToken\":\"bearer-secret-xyz\"}", item.AuthPayload);
        Assert.Equal("session_id=topsecretcookie", item.CookiesJson);
        Assert.Equal("{\"Host\":\"127.0.0.1\",\"Password\":\"proxy-pass\"}", item.ProxyJson);

        // Inspect raw SQLite columns directly to verify encryption at rest.
        var rawRow = await factory.ExecuteWithRetryAsync(async conn =>
            await conn.QuerySingleAsync<(string? Auth, string? Cookies, string? Proxy)>(
                "SELECT auth_payload, cookies_json, proxy_json FROM downloads WHERE id = @Id;",
                new { Id = item.Id }));

        Assert.True(SecretProtector.IsProtected(rawRow.Auth));
        Assert.True(SecretProtector.IsProtected(rawRow.Cookies));
        Assert.True(SecretProtector.IsProtected(rawRow.Proxy));
        Assert.DoesNotContain("bearer-secret-xyz", rawRow.Auth!, StringComparison.Ordinal);
        Assert.DoesNotContain("topsecretcookie", rawRow.Cookies!, StringComparison.Ordinal);
        Assert.DoesNotContain("proxy-pass", rawRow.Proxy!, StringComparison.Ordinal);

        // Repository transparently decrypts on read.
        var loaded = await repo.GetByIdAsync(item.Id);
        Assert.NotNull(loaded);
        Assert.Equal("{\"PasswordOrToken\":\"bearer-secret-xyz\"}", loaded.AuthPayload);
        Assert.Equal("session_id=topsecretcookie", loaded.CookiesJson);
        Assert.Equal("{\"Host\":\"127.0.0.1\",\"Password\":\"proxy-pass\"}", loaded.ProxyJson);
    }

    [Fact]
    public async Task RemoteWebHost_ConfinesSaveDirectory_RejectsQueryTokenOnApi_AndUsesSessionStorage()
    {
        var allowedRoot = Path.Combine(_tempDir, "Downloads");
        Directory.CreateDirectory(allowedRoot);
        var settings = new PortableSettings { DefaultDownloadDirectory = allowedRoot };

        var capturedSaveDirs = new List<string>();
        var engine = new CapturingEngine(capturedSaveDirs);
        var repo = new EmptyDownloadRepo();

        await using var host = new RemoteWebHostService(
            engine,
            repo,
            new CategorizationService(new EmptyRuleRepo()),
            new DummyEco(),
            settings);

        var apiKey = host.GenerateApiKey();
        await host.StartAsync("127.0.0.1", 0, apiKey);
        Assert.NotNull(host.ListeningUrl);

        using var http = new HttpClient { BaseAddress = new Uri(host.ListeningUrl) };

        // 1. Web UI stores API key in sessionStorage (not localStorage.setItem).
        var html = await http.GetStringAsync("/");
        Assert.Contains("sessionStorage.setItem(\"jdi_api_key\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("localStorage.setItem(\"jdi_api_key\"", html, StringComparison.Ordinal);

        // 2. Query-string ?access_token= is rejected on REST /api/* endpoints.
        var queryTokenRes = await http.GetAsync($"/api/downloads?access_token={apiKey}");
        Assert.Equal(HttpStatusCode.Unauthorized, queryTokenRes.StatusCode);

        // 3. With valid X-Api-Key header, SaveDirectory outside DefaultDownloadDirectory is blocked.
        http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var escapeAbs = await http.PostAsJsonAsync("/api/downloads", new
        {
            url = "https://example.com/payload.bin",
            saveDirectory = _tempDir // Parent of allowedRoot -> outside!
        });
        Assert.Equal(HttpStatusCode.BadRequest, escapeAbs.StatusCode);

        var escapeRel = await http.PostAsJsonAsync("/api/downloads", new
        {
            url = "https://example.com/payload.bin",
            saveDirectory = "..\\outside"
        });
        Assert.Equal(HttpStatusCode.BadRequest, escapeRel.StatusCode);

        var badScheme = await http.PostAsJsonAsync("/api/downloads", new
        {
            url = "file:///C:/Windows/win.ini"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badScheme.StatusCode);

        // 4. Relative subdirectory inside DefaultDownloadDirectory is allowed and resolved under root.
        var validSub = await http.PostAsJsonAsync("/api/downloads", new
        {
            url = "https://example.com/ok.zip",
            saveDirectory = "SubFolder"
        });
        Assert.Equal(HttpStatusCode.Created, validSub.StatusCode);
        Assert.Single(capturedSaveDirs);
        Assert.Equal(Path.Combine(allowedRoot, "SubFolder"), capturedSaveDirs[0]);
    }

    private sealed class CapturingEngine : IDownloadEngine
    {
        private readonly List<string> _saveDirs;
        public CapturingEngine(List<string> saveDirs) => _saveDirs = saveDirs;
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
        {
            _saveDirs.Add(request.SaveDirectory);
            return Task.FromResult(new DownloadItem
            {
                Id = "dl-cap-1",
                Url = request.Url,
                Filename = request.Filename ?? "file.bin",
                SaveDirectory = request.SaveDirectory,
                Status = DownloadStatus.Queued
            });
        }
        public Task StartAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyDownloadRepo : IDownloadRepository
    {
        public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default) => Task.FromResult<DownloadItem?>(null);
        public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadItem>>([]);
        public Task UpsertAsync(DownloadItem item, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateProgressAsync(string downloadId, long downloadedBytes, DownloadStatus status, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveChunksAsync(string downloadId, IReadOnlyList<DownloadChunk> chunks, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadChunk>>([]);
        public Task AppendLogAsync(string downloadId, string level, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(string downloadId, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadLogEntry>>([]);
    }

    private sealed class EmptyRuleRepo : ICategoryRuleRepository
    {
        public Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CategoryRule>>([]);
        public Task UpsertAsync(CategoryRule rule, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string ruleId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class DummyEco : IEcoPowerService
    {
        public PowerProfile CurrentProfile => PowerProfile.AcPower;
        public EcoPolicy CurrentPolicy => new(PowerProfile.AcPower, 8, 1_048_576, 300, true, false);
        public bool IsBackgroundMode => false;
        public int ActiveDownloadCount => 0;
        public event EventHandler<EcoPolicy>? PolicyChanged { add { } remove { } }
        public EcoPolicy GetEffectivePolicy(int requestedConnections) => CurrentPolicy;
        public void SetActiveDownloadCount(int activeCount) { }
        public void SetBackgroundMode(bool isBackground) { }
        public void RefreshPowerStatus() { }
        public void Dispose() { }
    }
}
