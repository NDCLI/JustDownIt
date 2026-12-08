using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Media;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Xunit;

namespace JustDownIt.Tests.Milestone5;

public sealed class MediaAndPopupRegressionTests
{
    private sealed class StubDownloadRepo : IDownloadRepository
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

    private sealed class FakeMediaEngine : IMediaEngine
    {
        public bool IsYtDlpAvailable { get; set; } = true;
        public bool IsFfmpegAvailable { get; set; }
        public DownloadItem NextDownloadResult { get; set; } = new()
        {
            Id = "m1",
            Filename = "video.mp4",
            Status = DownloadStatus.Completed
        };
        public int DownloadCallCount { get; private set; }
        public string? LastProbedCookies { get; private set; }
        public string? LastProbedReferer { get; private set; }

        public Task<MediaInfo> ProbeFormatsAsync(string url, CancellationToken ct = default) =>
            ProbeFormatsAsync(url, null, null, null, ct);

        public Task<MediaInfo> ProbeFormatsAsync(
            string url,
            string? cookies,
            string? referer,
            string? userAgent,
            CancellationToken ct = default)
        {
            LastProbedCookies = cookies;
            LastProbedReferer = referer;
            return Task.FromResult(new MediaInfo(
                SourceUrl: url,
                Title: "Demo Clip",
                Uploader: "Tester",
                Duration: TimeSpan.FromSeconds(42),
                ThumbnailUrl: null,
                Formats: [new MediaFormatOption("22", "mp4", 720, 1280, 30, "avc1", "mp4a", null, 5_000_000, "720p MP4")],
                AvailableSubtitles: []));
        }

        public string BuildDownloadArguments(MediaDownloadRequest request, string? ffmpegDirectory = null) => string.Empty;

        public Task<DownloadItem> DownloadMediaAsync(
            MediaDownloadRequest request,
            IProgress<MediaProgressUpdate>? progress = null,
            CancellationToken ct = default)
        {
            DownloadCallCount++;
            progress?.Report(new MediaProgressUpdate(50.0, 1000, 500, 1024, TimeSpan.FromSeconds(1)));
            return Task.FromResult(NextDownloadResult);
        }
    }

    private sealed class FakeToolUpdater(FakeMediaEngine engine, bool succeed = true) : IMediaToolUpdater
    {
        public int YtDlpUpdateCalls { get; private set; }

        public Task<MediaToolStatus> GetYtDlpStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new MediaToolStatus("yt-dlp", engine.IsYtDlpAvailable, "bin/yt-dlp.exe", "2026.01.01"));

        public Task<MediaToolStatus> GetFfmpegStatusAsync(CancellationToken ct = default) =>
            Task.FromResult(new MediaToolStatus("ffmpeg", engine.IsFfmpegAvailable, "bin/ffmpeg.exe", "7.1"));

        public Task<MediaToolUpdateResult> UpdateYtDlpAsync(CancellationToken ct = default)
        {
            YtDlpUpdateCalls++;
            if (succeed)
            {
                engine.IsYtDlpAvailable = true;
                return Task.FromResult(new MediaToolUpdateResult(true, "yt-dlp installed.", "2026.01.01"));
            }

            return Task.FromResult(new MediaToolUpdateResult(false, "Network offline."));
        }

        public Task<MediaToolUpdateResult> UpdateFfmpegAsync(CancellationToken ct = default)
        {
            if (succeed)
            {
                engine.IsFfmpegAvailable = true;
                return Task.FromResult(new MediaToolUpdateResult(true, "ffmpeg installed.", "7.1"));
            }

            return Task.FromResult(new MediaToolUpdateResult(false, "Network offline."));
        }
    }

    private sealed class RecordingEngine(bool throwOnEnqueue = false) : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public List<DownloadRequest> Enqueued { get; } = [];
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
        {
            if (throwOnEnqueue)
            {
                throw new IOException("Disk unavailable.");
            }

            Enqueued.Add(request);
            return Task.FromResult(new DownloadItem { Id = "dl-1", Url = request.Url, Filename = request.Filename ?? "file.bin" });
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

    private sealed class SlowProbeHandler : IDownloadProtocolHandler
    {
        public DownloadProtocol Protocol => DownloadProtocol.Http;
        public bool ProbeWasCanceled { get; private set; }
        public bool CanHandle(Uri uri) => uri.Scheme is "http" or "https";

        public async Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new ProbeResult(1024, true, "slow.bin", null, null, "application/octet-stream", request.Url);
            }
            catch (OperationCanceledException)
            {
                ProbeWasCanceled = true;
                throw;
            }
        }

        public Task DownloadAsync(DownloadTaskContext context, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class EmptyRuleRepo : ICategoryRuleRepository
    {
        public Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CategoryRule>>([]);
        public Task UpsertAsync(CategoryRule rule, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string ruleId, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public void BuildDownloadArguments_WithoutFfmpeg_UsesProgressiveFormatAndOmitsMergeFlag()
    {
        var engine = new YtDlpMediaEngine(new StubDownloadRepo());

        var bestArgs = engine.BuildDownloadArguments(
            new MediaDownloadRequest("https://www.youtube.com/watch?v=dQw4w9WgXcQ", @"C:\Downloads", FormatId: "best"),
            ffmpegDirectory: null);

        Assert.Contains("-f best[ext=mp4]/best", bestArgs, StringComparison.Ordinal);
        Assert.DoesNotContain("--merge-output-format", bestArgs, StringComparison.Ordinal);
        Assert.DoesNotContain("bestvideo+bestaudio", bestArgs, StringComparison.Ordinal);

        var hdArgs = engine.BuildDownloadArguments(
            new MediaDownloadRequest("https://www.youtube.com/watch?v=dQw4w9WgXcQ", @"C:\Downloads", FormatId: "1080p"),
            ffmpegDirectory: null);

        Assert.Contains("best[height<=1080][ext=mp4]/best[height<=1080]/best", hdArgs, StringComparison.Ordinal);
        Assert.DoesNotContain("--merge-output-format", hdArgs, StringComparison.Ordinal);
    }

    [Fact]
    public void ExtractCleanErrorMessage_ReturnsExplicitErrorLines()
    {
        const string stderr = "WARNING: [youtube] Falling back to generic\nERROR: Sign in to confirm you are not a bot\n";
        var cleaned = YtDlpMediaEngine.ExtractCleanErrorMessage(stderr, 1);

        Assert.Equal("ERROR: Sign in to confirm you are not a bot", cleaned);
    }

    [Fact]
    public async Task MediaDownloadViewModel_DoesNotCloseDialogWhenDownloadFails()
    {
        var mediaEngine = new FakeMediaEngine
        {
            NextDownloadResult = new DownloadItem
            {
                Id = "m-fail",
                Filename = "Video",
                Status = DownloadStatus.Failed,
                ErrorMessage = "ERROR: Video unavailable"
            }
        };
        using var vm = new MediaDownloadViewModel(mediaEngine, new PortableSettings { DefaultDownloadDirectory = Path.GetTempPath() });
        vm.Url = "https://www.youtube.com/watch?v=test123";

        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        await vm.DownloadCommand.ExecuteAsync(null);

        Assert.False(closed);
        Assert.Equal("ERROR: Video unavailable", vm.ErrorMessage);
        Assert.Equal(1, mediaEngine.DownloadCallCount);
    }

    [Fact]
    public async Task MediaDownloadViewModel_AutoInstallsYtDlpAndPassesBrowserCookiesOnProbeAndDownload()
    {
        var mediaEngine = new FakeMediaEngine { IsYtDlpAvailable = false };
        var updater = new FakeToolUpdater(mediaEngine, succeed: true);
        using var vm = new MediaDownloadViewModel(mediaEngine, new PortableSettings { DefaultDownloadDirectory = Path.GetTempPath() }, updater);

        vm.InitializeFromBrowser(new BrowserMediaDownloadRequestedEventArgs(
            url: "https://vimeo.com/123456789",
            title: "Vimeo Sample",
            cookies: "session=abc",
            referer: "https://vimeo.com/",
            userAgent: "TestUA/1.0",
            streamType: "media",
            formatPreset: "best"));

        Assert.True(vm.IsYtDlpMissing);

        var listChanged = 0;
        var accepted = false;
        vm.DownloadsListChanged += (_, _) => listChanged++;
        vm.CloseRequested += (_, ok) => accepted = ok;

        await vm.ProbeCommand.ExecuteAsync(null);
        Assert.Equal(1, updater.YtDlpUpdateCalls);
        Assert.False(vm.IsYtDlpMissing);
        Assert.Equal("session=abc", mediaEngine.LastProbedCookies);
        Assert.Equal("https://vimeo.com/", mediaEngine.LastProbedReferer);

        await vm.DownloadCommand.ExecuteAsync(null);
        Assert.True(accepted);
        Assert.True(listChanged >= 1);
        Assert.Equal(1, mediaEngine.DownloadCallCount);
    }

    [Fact]
    public async Task BrowserDownloadPopupViewModel_CancelsInFlightProbeAndEnqueuesImmediately()
    {
        var engine = new RecordingEngine();
        var slowHandler = new SlowProbeHandler();
        var categorizer = new CategorizationService(new EmptyRuleRepo());
        var settings = new PortableSettings { DefaultDownloadDirectory = Path.GetTempPath(), DefaultMaxConnections = 8 };
        using var vm = new BrowserDownloadPopupViewModel(engine, [slowHandler], categorizer, settings);

        var initTask = vm.InitializeAsync(new BrowserDownloadInterceptedEventArgs(
            url: "https://cdn.example.com/archive.zip",
            filename: "archive.zip",
            saveDirectory: Path.GetTempPath(),
            category: "Archives",
            reportedFileSize: 2048,
            headers: new Dictionary<string, string> { ["Referer"] = "https://example.com/" },
            cookies: "sid=xyz",
            mimeType: "application/zip"));

        await Task.Delay(50);

        bool? closedAccepted = null;
        vm.CloseRequested += (_, ok) => closedAccepted = ok;

        await vm.DownloadCommand.ExecuteAsync(null);
        await initTask;

        Assert.True(slowHandler.ProbeWasCanceled);
        Assert.True(closedAccepted);
        Assert.Single(engine.Enqueued);
        Assert.Equal("sid=xyz", engine.Enqueued[0].Cookies);
    }

    [Fact]
    public async Task AddDownloadViewModel_SurfacesEnqueueErrorInsteadOfFailingSilently()
    {
        var engine = new RecordingEngine(throwOnEnqueue: true);
        var vm = new AddDownloadViewModel(engine, new PortableSettings { DefaultDownloadDirectory = Path.GetTempPath() });
        vm.Url = "https://cdn.example.com/file.iso";

        var closed = false;
        vm.CloseRequested += (_, _) => closed = true;

        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.False(closed);
        Assert.Equal("Disk unavailable.", vm.ValidationError);
    }

    [Theory]
    [InlineData("https://www.instagram.com/reel/CxYz123/", null, null, true)]
    [InlineData("https://x.com/user/status/1234567890", null, null, true)]
    [InlineData("https://www.reddit.com/r/videos/comments/abc123/demo/", null, null, true)]
    [InlineData("https://www.tiktok.com/@creator/video/7412345678901234567", null, null, true)]
    [InlineData("https://v16-webapp-prime.tiktok.com/video/tos/useast2a/abc/?mime_type=video_mp4", "video", "video/mp4", false)]
    [InlineData("https://cdn.example.com/live/master.m3u8", null, null, true)]
    [InlineData("https://cdn.example.com/release.zip", null, "application/zip", false)]
    public void NamedPipeIpcServer_DetectsExpandedMediaPlatformsAndStreams(
        string url,
        string? streamType,
        string? mimeType,
        bool expected)
    {
        var result = NamedPipeIpcServer.IsMediaPlatformOrStreamUrl(new Uri(url), streamType, mimeType);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void YtDlpParser_HandlesNullNumericFieldsFromFacebookReelsWithoutCrashing()
    {
        const string facebookReelJson = """
            {
              "title": "Facebook Reel Demo",
              "uploader": null,
              "duration": null,
              "thumbnail": null,
              "formats": [
                {
                  "format_id": "sd",
                  "ext": "mp4",
                  "width": null,
                  "height": null,
                  "fps": null,
                  "vcodec": "avc1",
                  "acodec": "mp4a",
                  "filesize": null,
                  "filesize_approx": null,
                  "format_note": "SD"
                },
                {
                  "format_id": "hd",
                  "ext": "mp4",
                  "width": 720,
                  "height": 1280,
                  "fps": 30.0,
                  "vcodec": "avc1",
                  "acodec": "mp4a",
                  "filesize": null,
                  "filesize_approx": 4200000
                },
                {
                  "format_id": "sb0",
                  "ext": "mhtml",
                  "width": 160,
                  "height": 90,
                  "vcodec": "none",
                  "acodec": "none"
                }
              ],
              "subtitles": {}
            }
            """;

        var info = YtDlpParser.ParseInfoJson(facebookReelJson, "https://www.facebook.com/reel/1445366010889138");
        Assert.Equal("Facebook Reel Demo", info.Title);
        Assert.Null(info.Duration);
        Assert.Equal(2, info.Formats.Count); // mhtml storyboard filtered out
        Assert.Equal("hd", info.Formats[0].FormatId);
        Assert.Equal(1280, info.Formats[0].Height);
        Assert.Equal("sd", info.Formats[1].FormatId);
        Assert.Contains("SD", info.Formats[1].DisplayLabel, StringComparison.Ordinal);
    }

    [Fact]
    public void YtDlpMediaEngine_WritesValidRootDomainAndFutureExpiryInNetscapeCookies()
    {
        var cookieFile = YtDlpMediaEngine.WriteTemporaryNetscapeCookieFile(
            "https://www.facebook.com/reel/1445366010889138",
            "c_user=12345; xs=token_value");

        Assert.NotNull(cookieFile);
        try
        {
            var text = File.ReadAllText(cookieFile!);
            Assert.Contains(".facebook.com\tTRUE\t/\tTRUE\t2147483647\tc_user\t12345", text, StringComparison.Ordinal);
            Assert.DoesNotContain(".www.facebook.com", text, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(cookieFile))
            {
                File.Delete(cookieFile);
            }
        }
    }
}
