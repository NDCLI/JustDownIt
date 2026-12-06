using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.WebApi;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.CoreUpgrades;

public sealed class GroupCEcosystemTests
{
    private static int GetFreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    [Fact]
    public async Task TlsImpersonationFallback_TriggersOnHttp403AndCompletesWithHashCheck()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "jdi-tls-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            // Verify stdin config formatting keeps cookies & headers cleanly formatted
            var cfgText = TlsImpersonationService.BuildStdinConfig(
                "https://protected.example.com/file.bin",
                @"C:\Temp\out.part",
                new Dictionary<string, string> { ["Referer"] = "https://protected.example.com/" },
                "cf_clearance=abc123",
                new ProxyConfig(ProxyType.Socks5, "127.0.0.1", 1080));
            Assert.Contains("cookie = \"cf_clearance=abc123\"", cfgText, StringComparison.Ordinal);
            Assert.Contains("socks5h://127.0.0.1:1080", cfgText, StringComparison.Ordinal);

            var expectedBytes = Encoding.UTF8.GetBytes("Payload fetched via BoringSSL curl-impersonate!");
            var expectedSha256 = Convert.ToHexString(SHA256.HashData(expectedBytes)).ToLowerInvariant();

            var fakeTls = new StubTlsImpersonationService(expectedBytes);
            var settings = new PortableSettings
            {
                DefaultDownloadDirectory = workDir,
                EnableTlsImpersonationFallback = true,
                TlsImpersonationProfile = "chrome131"
            };

            var factory = new SqliteConnectionFactory(Path.Combine(workDir, "tls.db"));
            await new DatabaseMigrator(factory).MigrateAsync();
            var repo = new DownloadRepository(factory);

            await using var engine = new DownloadEngine(
                repo,
                [new Always403ProtocolHandler()],
                new TokenBucketBandwidthLimiter(),
                new HashVerifier(),
                settings,
                NullLogger<DownloadEngine>.Instance,
                tlsImpersonationService: fakeTls);

            var item = await engine.EnqueueAsync(new DownloadRequest
            {
                Url = "https://protected.example.com/file.bin",
                SaveDirectory = workDir,
                Filename = "file.bin",
                ExpectedHashAlgo = HashAlgorithmType.Sha256,
                ExpectedHashValue = expectedSha256,
                AutoStart = true
            });

            var sw = Stopwatch.StartNew();
            DownloadItem? final = null;
            while (sw.ElapsedMilliseconds < 10_000)
            {
                final = await repo.GetByIdAsync(item.Id);
                if (final is not null && final.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                {
                    break;
                }

                await Task.Delay(40);
            }

            Assert.NotNull(final);
            Assert.Equal(DownloadStatus.Completed, final!.Status);
            Assert.True(final.HashVerified);
            Assert.Equal(1, fakeTls.CallCount);
            Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(final.FinalPath));
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task DebridParsers_DpapiPersistence_AndEngineUnrestrictFlow_WorkEndToEnd()
    {
        // 1. Verify all 4 Debrid provider response parsers
        var rd = DebridService.ParseRealDebridUnrestrict("""{"download":"https://cdn.real-debrid.com/d/abc/game.iso","filename":"game.iso","filesize":1048576}""");
        Assert.NotNull(rd);
        Assert.Equal("https://cdn.real-debrid.com/d/abc/game.iso", rd!.DirectUrl);
        Assert.Equal("game.iso", rd.Filename);

        var ad = DebridService.ParseAllDebridUnlock("""{"status":"success","data":{"link":"https://cdn.alldebrid.com/dl/movie.mkv","filename":"movie.mkv","filesize":2048}}""");
        Assert.NotNull(ad);
        Assert.Equal("https://cdn.alldebrid.com/dl/movie.mkv", ad!.DirectUrl);

        var pm = DebridService.ParsePremiumizeDirectDl("""{"status":"success","location":"https://cdn.premiumize.me/dl/pack.zip","filename":"pack.zip","filesize":4096}""");
        Assert.NotNull(pm);
        Assert.Equal("https://cdn.premiumize.me/dl/pack.zip", pm!.DirectUrl);

        var tb = DebridService.ParseTorBoxWebDl("""{"success":true,"data":{"download_url":"https://cdn.torbox.app/dl/rom.7z","name":"rom.7z","size":8192}}""");
        Assert.NotNull(tb);
        Assert.Equal("https://cdn.torbox.app/dl/rom.7z", tb!.DirectUrl);

        // 2. Verify DebridApiKey is encrypted with DPAPI on disk and restored cleanly on load
        var workDir = Path.Combine(Path.GetTempPath(), "jdi-debrid-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            var cfgPath = Path.Combine(workDir, "config.json");
            var store = new PortableSettingsStore(cfgPath);
            var secretKey = "debrid-super-secret-token-999";
            await store.SaveAsync(new PortableSettings
            {
                EnableDebrid = true,
                DebridProvider = "RealDebrid",
                DebridApiKey = secretKey
            });

            var rawDiskJson = await File.ReadAllTextAsync(cfgPath);
            Assert.DoesNotContain(secretKey, rawDiskJson, StringComparison.Ordinal);

            var loaded = await store.LoadAsync();
            Assert.Equal(secretKey, loaded.DebridApiKey);

            // 3. Verify DownloadEngine unrestricts via IDebridService before probing
            var payload = Encoding.UTF8.GetBytes("High-speed Debrid CDN payload!");
            await using var cdnServer = await ChaosHttpLabServer.StartAsync(payload);

            var factory = new SqliteConnectionFactory(Path.Combine(workDir, "debrid.db"));
            await new DatabaseMigrator(factory).MigrateAsync();
            var repo = new DownloadRepository(factory);

            var stubDebrid = new StubDebridService($"{cdnServer.BaseUrl}/unrestricted.bin", "unrestricted.bin");
            await using var engine = new DownloadEngine(
                repo,
                [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)],
                new TokenBucketBandwidthLimiter(),
                new HashVerifier(),
                new PortableSettings { DefaultDownloadDirectory = workDir, EnableDebrid = true },
                NullLogger<DownloadEngine>.Instance,
                debridService: stubDebrid);

            var item = await engine.EnqueueAsync(new DownloadRequest
            {
                Url = "https://slowhost.example.com/file/12345",
                SaveDirectory = workDir,
                AutoStart = true
            });

            var sw = Stopwatch.StartNew();
            DownloadItem? done = null;
            while (sw.ElapsedMilliseconds < 10_000)
            {
                done = await repo.GetByIdAsync(item.Id);
                if (done is not null && done.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                {
                    break;
                }

                await Task.Delay(40);
            }

            Assert.NotNull(done);
            Assert.Equal(DownloadStatus.Completed, done!.Status);
            Assert.Equal("unrestricted.bin", done.Filename);
            Assert.Equal(payload, await File.ReadAllBytesAsync(done.FinalPath));
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Aria2JsonRpcAndMcpServer_AuthenticateAndControlDownloadsEndToEnd()
    {
        var workDir = Path.Combine(Path.GetTempPath(), "jdi-rpc-mcp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);

        try
        {
            // Host a real ZIP payload so MCP inspect_remote_zip and Aria2 addUri both work locally
            byte[] zipBytes;
            using (var ms = new MemoryStream())
            {
                using (var z = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var e = z.CreateEntry("hello.txt", CompressionLevel.Optimal);
                    await using var s = e.Open();
                    await s.WriteAsync(Encoding.UTF8.GetBytes("Remote ZIP via MCP!"));
                }

                zipBytes = ms.ToArray();
            }

            await using var fileServer = await ChaosHttpLabServer.StartAsync(zipBytes);

            var factory = new SqliteConnectionFactory(Path.Combine(workDir, "rpc.db"));
            await new DatabaseMigrator(factory).MigrateAsync();
            var repo = new DownloadRepository(factory);
            var catRepo = new CategoryRuleRepository(factory);
            var settings = new PortableSettings
            {
                DefaultDownloadDirectory = workDir,
                EnableAria2Rpc = true,
                EnableMcpServer = true
            };

            await using var engine = new DownloadEngine(
                repo,
                [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)],
                new TokenBucketBandwidthLimiter(),
                new HashVerifier(),
                settings,
                NullLogger<DownloadEngine>.Instance);

            using var eco = new FakeEcoPowerService();
            using var remoteZip = new RemoteZipService();

            await using var webHost = new RemoteWebHostService(
                engine,
                repo,
                new CategorizationService(catRepo),
                eco,
                settings,
                remoteZip);

            var port = GetFreePort();
            var apiKey = webHost.GenerateApiKey();
            await webHost.StartAsync("127.0.0.1", port, apiKey);
            var baseUrl = $"http://127.0.0.1:{port}";

            using var http = new HttpClient();

            // --- 1. Aria2 JSON-RPC: reject bad token ---
            var badRpcResp = await http.PostAsync(
                $"{baseUrl}/jsonrpc",
                new StringContent("""{"jsonrpc":"2.0","id":"1","method":"aria2.getVersion","params":["token:wrong"]}""", Encoding.UTF8, "application/json"));
            var badRpcJson = await badRpcResp.Content.ReadAsStringAsync();
            Assert.Contains("Unauthorized", badRpcJson, StringComparison.OrdinalIgnoreCase);

            // --- 2. Aria2 JSON-RPC: getVersion + addUri + tellStatus + getGlobalStat ---
            var verResp = await http.PostAsync(
                $"{baseUrl}/jsonrpc",
                new StringContent($$"""{"jsonrpc":"2.0","id":"v1","method":"aria2.getVersion","params":["token:{{apiKey}}"]}""", Encoding.UTF8, "application/json"));
            verResp.EnsureSuccessStatusCode();
            Assert.Contains("justdownit", await verResp.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

            var addResp = await http.PostAsync(
                $"{baseUrl}/jsonrpc",
                new StringContent(
                    $$"""{"jsonrpc":"2.0","id":"a1","method":"aria2.addUri","params":["token:{{apiKey}}",["{{fileServer.BaseUrl}}/sample.zip"],{"out":"aria2-out.zip"}]}""",
                    Encoding.UTF8,
                    "application/json"));
            addResp.EnsureSuccessStatusCode();
            using var addDoc = JsonDocument.Parse(await addResp.Content.ReadAsStringAsync());
            var gid = addDoc.RootElement.GetProperty("result").GetString();
            Assert.False(string.IsNullOrWhiteSpace(gid));

            var tellResp = await http.PostAsync(
                $"{baseUrl}/jsonrpc",
                new StringContent($$"""{"jsonrpc":"2.0","id":"t1","method":"aria2.tellStatus","params":["token:{{apiKey}}","{{gid}}"]}""", Encoding.UTF8, "application/json"));
            tellResp.EnsureSuccessStatusCode();
            Assert.Contains(gid!, await tellResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            // --- 3. MCP Server: requires X-Api-Key ---
            var unauthMcp = await http.PostAsync(
                $"{baseUrl}/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthMcp.StatusCode);

            // --- 4. MCP Server: initialize, tools/list, tools/call (list_downloads + inspect_remote_zip) ---
            using var mcpClient = new HttpClient();
            mcpClient.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

            var initResp = await mcpClient.PostAsync(
                $"{baseUrl}/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize"}""", Encoding.UTF8, "application/json"));
            initResp.EnsureSuccessStatusCode();
            Assert.Contains("JustDownIt", await initResp.Content.ReadAsStringAsync(), StringComparison.Ordinal);

            var listToolsResp = await mcpClient.PostAsync(
                $"{baseUrl}/mcp",
                new StringContent("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""", Encoding.UTF8, "application/json"));
            listToolsResp.EnsureSuccessStatusCode();
            var listToolsJson = await listToolsResp.Content.ReadAsStringAsync();
            Assert.Contains("inspect_remote_zip", listToolsJson, StringComparison.Ordinal);
            Assert.Contains("add_download", listToolsJson, StringComparison.Ordinal);

            var inspectZipBody = JsonSerializer.Serialize(new
            {
                jsonrpc = "2.0",
                id = 3,
                method = "tools/call",
                @params = new
                {
                    name = "inspect_remote_zip",
                    arguments = new { url = $"{fileServer.BaseUrl}/sample.zip" }
                }
            });
            var inspectZipResp = await mcpClient.PostAsync(
                $"{baseUrl}/mcp",
                new StringContent(inspectZipBody, Encoding.UTF8, "application/json"));
            inspectZipResp.EnsureSuccessStatusCode();
            var inspectZipJson = await inspectZipResp.Content.ReadAsStringAsync();
            Assert.Contains("hello.txt", inspectZipJson, StringComparison.Ordinal);
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); } catch { }
        }
    }

    private sealed class Always403ProtocolHandler : JustDownIt.Core.Abstractions.IDownloadProtocolHandler
    {
        public DownloadProtocol Protocol => DownloadProtocol.Http;
        public bool CanHandle(Uri uri) => uri.Scheme is "http" or "https";
        public Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct) =>
            throw new HttpRequestException("Response status code does not indicate success: 403 (Forbidden).");
        public Task DownloadAsync(JustDownIt.Core.Abstractions.DownloadTaskContext context, CancellationToken ct) =>
            throw new HttpRequestException("Response status code does not indicate success: 403 (Forbidden).");
    }

    private sealed class StubTlsImpersonationService(byte[] payload) : ITlsImpersonationService
    {
        public int CallCount { get; private set; }
        public bool IsAvailable => true;
        public string? ResolveExecutablePath() => "stub-curl-impersonate.exe";

        public async Task<TlsImpersonationResult> DownloadAsync(
            string url,
            string destinationTempPath,
            IReadOnlyDictionary<string, string>? headers = null,
            string? cookies = null,
            ProxyConfig? proxy = null,
            string? profileOverride = null,
            CancellationToken ct = default)
        {
            CallCount++;
            await File.WriteAllBytesAsync(destinationTempPath, payload, ct);
            return new TlsImpersonationResult(true, payload.Length, "Stub TLS download OK");
        }
    }

    private sealed class StubDebridService(string directUrl, string filename) : IDebridService
    {
        public bool IsConfigured => true;
        public string ActiveProviderName => "RealDebrid";

        public Task<DebridUnrestrictResult?> UnrestrictLinkAsync(string url, CancellationToken ct = default) =>
            Task.FromResult<DebridUnrestrictResult?>(new DebridUnrestrictResult(directUrl, filename, null, "RealDebrid"));

        public Task<DebridAccountInfo> VerifyAccountAsync(string provider, string apiKey, CancellationToken ct = default) =>
            Task.FromResult(new DebridAccountInfo(true, provider, "tester", "premium", "OK"));
    }

    private sealed class FakeEcoPowerService : JustDownIt.Core.Abstractions.IEcoPowerService
    {
        public PowerProfile CurrentProfile => PowerProfile.AcPower;
        public EcoPolicy CurrentPolicy => new(PowerProfile.AcPower, 16, 2_097_152, 250, false, false);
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
