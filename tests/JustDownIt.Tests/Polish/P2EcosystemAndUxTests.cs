using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using JustDownIt.Core;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Ipc;
using JustDownIt.Core.Media;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using JustDownIt.Desktop.Views;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class P2EcosystemAndUxTests : IDisposable
{
    private readonly string _tempDir;

    public P2EcosystemAndUxTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_P2_" + Guid.NewGuid().ToString("N"));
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
    public async Task MediaToolUpdaterService_DownloadsYtDlpAndExtractsFfmpegFromArchiveAtomically()
    {
        // Build a valid in-memory zip containing nested bin/ffmpeg.exe and bin/ffprobe.exe
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var ffEntry = zip.CreateEntry("ffmpeg-7.1-essentials_build/bin/ffmpeg.exe");
                await using (var s = ffEntry.Open())
                {
                    await s.WriteAsync("FAKE-FFMPEG-BINARY"u8.ToArray());
                }

                var probeEntry = zip.CreateEntry("ffmpeg-7.1-essentials_build/bin/ffprobe.exe");
                await using (var s = probeEntry.Open())
                {
                    await s.WriteAsync("FAKE-FFPROBE-BINARY"u8.ToArray());
                }
            }

            zipBytes = ms.ToArray();
        }

        using var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri.EndsWith("yt-dlp.exe", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent("FAKE-YTDLP-BINARY"u8.ToArray())
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(zipBytes)
            };
        });

        using var updater = new MediaToolUpdaterService(
            baseDirectoryOverride: _tempDir,
            httpHandler: handler,
            ytDlpDownloadUrl: "https://mock.local/yt-dlp.exe",
            ffmpegZipUrl: "https://mock.local/ffmpeg.zip");

        var initialYt = await updater.GetYtDlpStatusAsync();
        var initialFf = await updater.GetFfmpegStatusAsync();
        Assert.False(initialYt.IsInstalled);
        Assert.False(initialFf.IsInstalled);

        var ytRes = await updater.UpdateYtDlpAsync();
        Assert.True(ytRes.Success);
        Assert.True(File.Exists(AppPaths.GetYtDlpPath(_tempDir)));
        Assert.False(File.Exists(AppPaths.GetYtDlpPath(_tempDir) + ".tmp"));

        var ffRes = await updater.UpdateFfmpegAsync();
        Assert.True(ffRes.Success);
        Assert.True(File.Exists(AppPaths.GetFfmpegPath(_tempDir)));
        Assert.True(File.Exists(Path.Combine(AppPaths.GetBinDirectory(_tempDir), "ffprobe.exe")));
        Assert.Empty(Directory.GetFiles(AppPaths.GetBinDirectory(_tempDir), "*.zip"));

        Assert.Equal("7.1-essentials_build", MediaToolUpdaterService.ParseFfmpegVersion("ffmpeg version 7.1-essentials_build Copyright (c) 2000-2025"));
    }

    [Fact]
    public async Task ExtensionFilterRules_ParseAndSyncIgnoredDomainsAndExtensionsViaIpc()
    {
        var domains = ExtensionFilterRules.ParseDomains("https://banking.example.com/login, *.intranet.local;\nlocalhost\nLOCALHOST");
        Assert.Equal(["banking.example.com", "intranet.local", "localhost"], domains);

        var exts = ExtensionFilterRules.ParseExtensions("mp4, *.MKV; .zip, MP4", [".zip"]);
        Assert.Equal([".mp4", ".MKV", ".zip"], exts);

        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            ExtensionInterceptMinSizeMb = 12,
            ExtensionIgnoredDomains = "localhost, banking.example.com",
            ExtensionMonitoredExtensions = ".iso, .mp4, .7z"
        };

        await using var ipc = new NamedPipeIpcServer(
            new StubEngine(),
            new CategorizationService(new EmptyRuleRepo()),
            settings,
            NullLogger<NamedPipeIpcServer>.Instance,
            pipeName: "JustDownIt_TestPipe_" + Guid.NewGuid().ToString("N"),
            loopbackBridgePort: -1);

        var responseJson = await ipc.ProcessMessageAsync(
            "{\"type\":\"get_config\",\"requestId\":\"req-cfg-1\"}",
            CancellationToken.None);

        using var doc = JsonDocument.Parse(responseJson);
        Assert.Equal("config_sync", doc.RootElement.GetProperty("type").GetString());
        Assert.Equal(12L * 1_048_576L, doc.RootElement.GetProperty("minFileSizeBytes").GetInt64());

        var syncedDomains = doc.RootElement.GetProperty("ignoredDomains").EnumerateArray();
        var domainList = new List<string>();
        foreach (var el in syncedDomains)
        {
            domainList.Add(el.GetString()!);
        }

        Assert.Equal(["localhost", "banking.example.com"], domainList);

        var syncedExts = doc.RootElement.GetProperty("monitoredExtensions").EnumerateArray();
        var extList = new List<string>();
        foreach (var el in syncedExts)
        {
            extList.Add(el.GetString()!);
        }

        Assert.Equal([".iso", ".mp4", ".7z"], extList);
    }

    [Fact]
    public async Task RefreshAddressViewModel_ValidatesUrl_RefreshesEngineWithCookies_AndDialogInheritsAppFluentWindow()
    {
        Assert.True(typeof(AppFluentWindow).IsAssignableFrom(typeof(RefreshAddressDialog)));

        var engine = new CapturingRefreshEngine();
        var item = new DownloadItem
        {
            Id = "dl-exp-1",
            Filename = "big-release.iso",
            Url = "https://cdn.example.com/old-expired-token/big-release.iso",
            CookiesJson = "old=1",
            TotalBytes = 100_000_000,
            DownloadedBytes = 42_000_000,
            Status = DownloadStatus.Failed
        };
        var repo = new SingleItemRepo(item);

        var vm = new RefreshAddressViewModel(engine, repo, new StubLocalization());
        bool? closeResult = null;
        vm.CloseRequested += (_, ok) => closeResult = ok;

        await vm.LoadAsync(item.Id);
        Assert.Equal("big-release.iso", vm.Filename);
        Assert.Equal(item.Url, vm.NewUrl);
        Assert.Equal("old=1", vm.Cookies);

        // Invalid / disallowed scheme is rejected cleanly.
        vm.NewUrl = "file:///C:/Windows/win.ini";
        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Null(closeResult);
        Assert.Null(engine.LastRefreshedUrl);

        // Valid fresh URL + updated cookie triggers engine refresh and closes with true.
        vm.NewUrl = "https://cdn.example.com/fresh-token-999/big-release.iso";
        vm.Cookies = "session=fresh_cookie_abc";
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.Null(vm.ErrorMessage);
        Assert.True(closeResult);
        Assert.Equal("dl-exp-1", engine.LastDownloadId);
        Assert.Equal("https://cdn.example.com/fresh-token-999/big-release.iso", engine.LastRefreshedUrl);
        Assert.Equal("session=fresh_cookie_abc", engine.LastRefreshedCookies);
    }

    [Fact]
    public async Task UiContrastAndHttpThroughputFixes_LiftDarkAccents_UseFastLimiter_AndUseParallelHttp11Sockets()
    {
        // 1. Dark/desaturated accents like Slate #5D5A58 are lifted to bright high-contrast colors on Dark Mode graphs.
        var darkSlate = Color.FromRgb(0x5D, 0x5A, 0x58);
        var liftedDark = ThemeManagerService.EnsureHighContrastAccent(darkSlate, isDark: true);
        var liftedLum = (0.2126 * (liftedDark.R / 255.0)) + (0.7152 * (liftedDark.G / 255.0)) + (0.0722 * (liftedDark.B / 255.0));
        Assert.True(liftedLum > 0.50, $"Expected high-contrast lifted accent luminance > 0.50, got {liftedLum:F2}");

        var brightOnLight = ThemeManagerService.EnsureHighContrastAccent(Color.FromRgb(0xF8, 0xFA, 0xFC), isDark: false);
        var lightLum = (0.2126 * (brightOnLight.R / 255.0)) + (0.7152 * (brightOnLight.G / 255.0)) + (0.0722 * (brightOnLight.B / 255.0));
        Assert.True(lightLum < 0.65, $"Expected darkened accent on Light Mode < 0.65, got {lightLum:F2}");

        // 2. Lock-free fast path in TokenBucketBandwidthLimiter completes synchronously when unlimited.
        var limiter = new TokenBucketBandwidthLimiter();
        var fastTask = limiter.ThrottleAsync("dl-fast", 262_144, CancellationToken.None);
        Assert.True(fastTask.IsCompletedSuccessfully);

        // 3. Multi-segment HTTP range downloads negotiate independent HTTP/1.1 connections for parallel throughput.
        var payload = new byte[512 * 1024];
        Random.Shared.NextBytes(payload);
        var observedProtocols = new List<string>();

        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var app = builder.Build();
        app.MapMethods("/fast.bin", ["HEAD", "GET"], async ctx =>
        {
            ctx.Response.Headers.AcceptRanges = "bytes";
            if (HttpMethods.IsHead(ctx.Request.Method))
            {
                ctx.Response.ContentLength = payload.Length;
                return;
            }

            lock (observedProtocols)
            {
                observedProtocols.Add(ctx.Request.Protocol);
            }

            var range = ctx.Request.Headers.Range.ToString();
            if (range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            {
                var parts = range["bytes=".Length..].Split('-', 2);
                var start = int.Parse(parts[0], CultureInfo.InvariantCulture);
                var end = int.Parse(parts[1], CultureInfo.InvariantCulture);
                var len = end - start + 1;
                ctx.Response.StatusCode = StatusCodes.Status206PartialContent;
                ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{payload.Length}";
                ctx.Response.ContentLength = len;
                await ctx.Response.Body.WriteAsync(payload.AsMemory(start, len));
                return;
            }

            ctx.Response.ContentLength = payload.Length;
            await ctx.Response.Body.WriteAsync(payload);
        });
        await app.StartAsync();

        var dbPath = Path.Combine(_tempDir, "fast_http.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();
        var repo = new DownloadRepository(factory);

        using var httpHandler = new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance);
        await using var engine = new DownloadEngine(
            repo,
            [httpHandler],
            limiter,
            new HashVerifier(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir, DefaultMaxConnections = 8 },
            NullLogger<DownloadEngine>.Instance);

        var created = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{app.Urls.First()}/fast.bin",
            SaveDirectory = _tempDir,
            Filename = "fast.bin",
            MaxConnections = 8,
            AutoStart = true
        });

        DownloadItem? done = null;
        for (var i = 0; i < 100; i++)
        {
            done = await repo.GetByIdAsync(created.Id);
            if (done?.Status is DownloadStatus.Completed or DownloadStatus.Failed)
            {
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(done);
        Assert.Equal(DownloadStatus.Completed, done.Status);
        Assert.Equal(payload, await File.ReadAllBytesAsync(done.FinalPath));
        Assert.NotEmpty(observedProtocols);
        Assert.All(observedProtocols, static p => Assert.Equal("HTTP/1.1", p));
    }

    [Fact]
    public async Task TurboAutoScalingAndDoubleBufferedSparseWriter_ScaleCleanlyAndPreserveExactBytes()
    {
        // 1. Turbo auto-scaling adapts cleanly by file size, power profile, and low-impact mode.
        Assert.Equal(1, HttpProtocolHandler.ComputeEffectiveWorkerCount(16, 100L * 1024 * 1024, false, true, false, true));
        Assert.Equal(16, HttpProtocolHandler.ComputeEffectiveWorkerCount(8, 8L * 1024 * 1024, true, true, false, true));
        Assert.Equal(32, HttpProtocolHandler.ComputeEffectiveWorkerCount(8, 24L * 1024 * 1024, true, true, false, true));
        Assert.Equal(48, HttpProtocolHandler.ComputeEffectiveWorkerCount(8, 200L * 1024 * 1024, true, true, false, true));
        Assert.Equal(8, HttpProtocolHandler.ComputeEffectiveWorkerCount(8, 200L * 1024 * 1024, true, false, false, true));
        Assert.Equal(8, HttpProtocolHandler.ComputeEffectiveWorkerCount(8, 200L * 1024 * 1024, true, true, true, true));
        Assert.Equal(8, HttpProtocolHandler.ComputeEffectiveWorkerCount(8, 200L * 1024 * 1024, true, true, false, false));

        // 2. Sparse NTFS pre-allocation + ping-pong double-buffered concurrent out-of-order writes produce byte-exact output.
        const int totalBytes = 6 * 1024 * 1024;
        const int workers = 24;
        const int chunkSize = totalBytes / workers;
        var expected = new byte[totalBytes];
        Random.Shared.NextBytes(expected);

        var outPath = Path.Combine(_tempDir, "sparse_doublebuf.part");
        await using (var writer = new ZeroMergeFileWriter(outPath, totalBytes))
        {
            var tasks = new Task[workers];
            for (var i = 0; i < workers; i++)
            {
                // Deliberately write in reverse order so highest offset writes first (tests NTFS sparse + out-of-order writes).
                var idx = workers - 1 - i;
                var start = idx * chunkSize;
                var len = idx == workers - 1 ? totalBytes - start : chunkSize;
                tasks[i] = Task.Run(async () =>
                {
                    long lastCommitted = start;
                    await using var bufWriter = writer.CreateBufferedWriter(65_536, committed => lastCommitted = committed);
                    var offset = 0;
                    while (offset < len)
                    {
                        var slice = Math.Min(32_768, len - offset);
                        await bufWriter.AppendAsync(start + offset, expected.AsMemory(start + offset, slice), CancellationToken.None);
                        offset += slice;
                    }

                    await bufWriter.FlushAsync(CancellationToken.None);
                    Assert.Equal(start + len, lastCommitted);
                });
            }

            await Task.WhenAll(tasks);
        }

        var actual = await File.ReadAllBytesAsync(outPath);
        Assert.Equal(expected, actual);
    }

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }

    private sealed class StubEngine : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default) => Task.FromResult(new DownloadItem());
        public Task StartAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CapturingRefreshEngine : IDownloadEngine
    {
        public string? LastDownloadId { get; private set; }
        public string? LastRefreshedUrl { get; private set; }
        public string? LastRefreshedCookies { get; private set; }

        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default) => Task.FromResult(new DownloadItem());
        public Task StartAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default)
        {
            LastDownloadId = downloadId;
            LastRefreshedUrl = newUrl;
            LastRefreshedCookies = cookies;
            return Task.CompletedTask;
        }
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class SingleItemRepo : IDownloadRepository
    {
        private readonly DownloadItem _item;
        public SingleItemRepo(DownloadItem item) => _item = item;
        public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(string.Equals(id, _item.Id, StringComparison.Ordinal) ? _item : null);
        public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadItem>>([_item]);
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

    private sealed class StubLocalization : ILocalizationService
    {
        public string CurrentLanguageCode { get; private set; } = "en";
        public string EffectiveLanguage => "en";
        public CultureInfo Culture => CultureInfo.GetCultureInfo("en-US");
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public event EventHandler? LanguageChanged { add { } remove { } }
        public string this[string key] => Get(key);
        public string Get(string key) => LocalizationManager.EnglishStrings.TryGetValue(key, out var val) ? val : key;
        public string Format(string key, params object[] args) => string.Format(Culture, Get(key), args);
        public void SetLanguage(string? languageCode) => CurrentLanguageCode = string.IsNullOrWhiteSpace(languageCode) ? "en" : languageCode;
    }
}
