using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Media;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Serilog.Core;
using Serilog.Events;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class AutoConvertDiagnosticsAndMediaUiTests : IDisposable
{
    private readonly string _tempDir;

    public AutoConvertDiagnosticsAndMediaUiTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_V024_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task PostProcessor_AutoConvert_SaveAsCopy_KeepsOriginalAndCreatesConvertedFile()
    {
        var inputMkv = Path.Combine(_tempDir, "sample_video.mkv");
        await File.WriteAllBytesAsync(inputMkv, new byte[] { 1, 2, 3, 4 });

        var invokedArgs = new List<string>();
        var processor = new PostProcessor(
            NullLogger<PostProcessor>.Instance,
            processRunner: (_, args, _) =>
            {
                invokedArgs.Add(args);
                var outPath = ExtractQuotedOutputPath(args);
                File.WriteAllBytes(outPath, new byte[] { 9, 8, 7, 6, 5 });
                return Task.FromResult(0);
            },
            defenderPathResolver: () => null,
            ffmpegPathResolver: () => "ffmpeg.exe");

        var item = new DownloadItem { Id = "1", FinalPath = inputMkv, Filename = "sample_video.mkv" };
        var opts = new PostProcessOptions(
            AutoExtractArchives: false,
            ScanWithWindowsDefender: false,
            AutoMoveDirectory: null,
            CompletionAction: PostCompletionAction.None,
            AutoConvertMedia: true,
            AutoConvertVideoFormat: "mp4",
            AutoConvertAudioFormat: "mp3",
            AutoConvertOverwriteOriginal: false);

        var result = await processor.ExecuteAsync(item, opts);

        Assert.True(result.Converted);
        Assert.NotNull(result.ConvertedFilePath);
        Assert.EndsWith("sample_video.mp4", result.ConvertedFilePath!, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(inputMkv)); // Original preserved in Save-as-copy mode
        Assert.True(File.Exists(result.ConvertedFilePath!));
        Assert.Single(invokedArgs);
        Assert.Contains("-c:v copy", invokedArgs[0], StringComparison.Ordinal);
        Assert.Contains("-movflags +faststart", invokedArgs[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostProcessor_AutoConvert_OverwriteOriginal_ReplacesAudioFile()
    {
        var inputM4a = Path.Combine(_tempDir, "track.m4a");
        await File.WriteAllBytesAsync(inputM4a, new byte[] { 1, 2, 3, 4 });

        string? capturedArgs = null;
        var processor = new PostProcessor(
            NullLogger<PostProcessor>.Instance,
            processRunner: (_, args, _) =>
            {
                capturedArgs = args;
                var outPath = ExtractQuotedOutputPath(args);
                File.WriteAllBytes(outPath, new byte[] { 4, 3, 2, 1, 0 });
                return Task.FromResult(0);
            },
            defenderPathResolver: () => null,
            ffmpegPathResolver: () => "ffmpeg.exe");

        var item = new DownloadItem { Id = "2", FinalPath = inputM4a, Filename = "track.m4a" };
        var opts = new PostProcessOptions(
            AutoExtractArchives: false,
            ScanWithWindowsDefender: false,
            AutoMoveDirectory: null,
            CompletionAction: PostCompletionAction.None,
            AutoConvertMedia: true,
            AutoConvertVideoFormat: "mp4",
            AutoConvertAudioFormat: "mp3",
            AutoConvertOverwriteOriginal: true);

        var result = await processor.ExecuteAsync(item, opts);

        Assert.True(result.Converted);
        Assert.NotNull(result.FinalPathAfterMove);
        Assert.EndsWith("track.mp3", result.FinalPathAfterMove!, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(inputM4a)); // Original removed in Overwrite mode
        Assert.True(File.Exists(result.FinalPathAfterMove!));
        Assert.Contains("-vn -c:a libmp3lame", capturedArgs ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PostProcessor_AutoConvert_SkipsWhenAlreadyMatchingTargetFormat()
    {
        var inputMp4 = Path.Combine(_tempDir, "already.mp4");
        await File.WriteAllBytesAsync(inputMp4, new byte[] { 1, 2, 3 });

        var calls = 0;
        var processor = new PostProcessor(
            NullLogger<PostProcessor>.Instance,
            processRunner: (_, _, _) =>
            {
                calls++;
                return Task.FromResult(0);
            },
            defenderPathResolver: () => null,
            ffmpegPathResolver: () => "ffmpeg.exe");

        var item = new DownloadItem { Id = "3", FinalPath = inputMp4, Filename = "already.mp4" };
        var opts = new PostProcessOptions(
            false, false, null, PostCompletionAction.None,
            AutoConvertMedia: true,
            AutoConvertVideoFormat: "mp4",
            AutoConvertAudioFormat: "mp3",
            AutoConvertOverwriteOriginal: true);

        var result = await processor.ExecuteAsync(item, opts);

        Assert.False(result.Converted);
        Assert.Equal(0, calls);
        Assert.True(File.Exists(inputMp4));
    }

    [Fact]
    public async Task PostProcessor_AutoConvert_FallsBackToTranscodeWhenRemuxFails()
    {
        var inputWebm = Path.Combine(_tempDir, "clip.webm");
        await File.WriteAllBytesAsync(inputWebm, new byte[] { 1, 2, 3, 4 });

        var calls = new List<string>();
        var processor = new PostProcessor(
            NullLogger<PostProcessor>.Instance,
            processRunner: (_, args, _) =>
            {
                calls.Add(args);
                if (calls.Count == 1)
                {
                    return Task.FromResult(1); // Simulate incompatible codec for -c:v copy
                }

                var outPath = ExtractQuotedOutputPath(args);
                File.WriteAllBytes(outPath, new byte[] { 7, 7, 7, 7 });
                return Task.FromResult(0);
            },
            defenderPathResolver: () => null,
            ffmpegPathResolver: () => "ffmpeg.exe");

        var item = new DownloadItem { Id = "4", FinalPath = inputWebm, Filename = "clip.webm" };
        var opts = new PostProcessOptions(
            false, false, null, PostCompletionAction.None,
            AutoConvertMedia: true,
            AutoConvertVideoFormat: "mp4",
            AutoConvertAudioFormat: "mp3",
            AutoConvertOverwriteOriginal: false);

        var result = await processor.ExecuteAsync(item, opts);

        Assert.True(result.Converted);
        Assert.Equal(2, calls.Count);
        Assert.Contains("-c:v copy", calls[0], StringComparison.Ordinal);
        Assert.Contains("-c:v libx264", calls[1], StringComparison.Ordinal);
    }

    [Fact]
    public void MediaFormatRowViewModel_BuildsQualitySizeExtensionAndIcon()
    {
        var videoOpt = new MediaFormatOption(
            FormatId: "137",
            Extension: "mp4",
            Height: 1080,
            Width: 1920,
            Fps: 60,
            VideoCodec: "avc1.640028",
            AudioCodec: "mp4a.40.2",
            DynamicRange: "HDR",
            FileSizeBytes: 44_040_192,
            DisplayLabel: "1080p60 mp4");

        var videoRow = new MediaFormatRowViewModel(videoOpt, "https://i.ytimg.com/vi/abc/hqdefault.jpg");
        Assert.Equal("137", videoRow.FormatId);
        Assert.Contains("1080p60", videoRow.QualityDisplay, StringComparison.Ordinal);
        Assert.Contains("HDR", videoRow.QualityDisplay, StringComparison.Ordinal);
        Assert.Contains("avc1 / mp4a", videoRow.QualityDisplay, StringComparison.Ordinal);
        Assert.Equal("42.00 MB", videoRow.SizeDisplay);
        Assert.Equal("MP4", videoRow.ExtensionUpper);
        Assert.Equal("Video24", videoRow.IconSymbol);
        Assert.True(videoRow.HasThumbnail);

        var audioOpt = new MediaFormatOption(
            FormatId: "251",
            Extension: "webm",
            Height: null,
            Width: null,
            Fps: null,
            VideoCodec: "none",
            AudioCodec: "opus",
            DynamicRange: null,
            FileSizeBytes: null,
            DisplayLabel: "audio opus");

        var audioRow = new MediaFormatRowViewModel(audioOpt, "https://i.ytimg.com/vi/abc/hqdefault.jpg");
        Assert.True(audioRow.IsAudioOnly);
        Assert.Equal("Audio · opus", audioRow.QualityDisplay);
        Assert.Equal("—", audioRow.SizeDisplay);
        Assert.Equal("WEBM", audioRow.ExtensionUpper);
        Assert.Equal("MusicNote224", audioRow.IconSymbol);
        Assert.False(audioRow.HasThumbnail);
    }

    [Fact]
    public void MediaDownloadViewModel_CopyErrorCommand_CopiesErrorTextAndTogglesState()
    {
        string? copied = null;
        var vm = new MediaDownloadViewModel(
            new FakeMediaEngine(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir },
            mediaToolUpdater: null,
            clipboardSetter: text => copied = text);

        vm.ErrorMessage = "yt-dlp probe failed: ERROR: Unsupported URL";
        Assert.False(vm.ErrorCopied);

        vm.CopyErrorCommand.Execute(null);

        Assert.Equal("yt-dlp probe failed: ERROR: Unsupported URL", copied);
        Assert.True(vm.ErrorCopied);

        vm.ErrorMessage = "Another error";
        Assert.False(vm.ErrorCopied);
    }

    [Fact]
    public async Task DiagnosticsService_RedactsSecrets_TogglesLiveLogLevel_AndExportsZipBundle()
    {
        var baseDir = Path.Combine(_tempDir, "appbase");
        var logsDir = Path.Combine(baseDir, "logs");
        Directory.CreateDirectory(logsDir);

        var logPath = Path.Combine(logsDir, "justdownit-20261209.log");
        await File.WriteAllTextAsync(
            logPath,
            "2026-12-09 [INF] Started\n2026-12-09 [DBG] Header Cookie: c_user=99999; xs=secretval\n",
            Encoding.UTF8);

        var levelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
        var diag = new DiagnosticsService(levelSwitch, nativeMessagingInstaller: null, baseDirectoryOverride: baseDir);

        Assert.False(diag.IsDetailedLoggingEnabled);
        diag.SetDetailedLogging(true);
        Assert.True(diag.IsDetailedLoggingEnabled);
        Assert.Equal(LogEventLevel.Debug, levelSwitch.MinimumLevel);

        var tail = diag.ReadRecentLogTail(20);
        Assert.Contains("Started", tail, StringComparison.Ordinal);

        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            RemoteWebApiKey = "super-secret-web-api-key",
            DebridApiKey = "super-secret-debrid-key",
            EnableDetailedActivityLog = true
        };

        var zipPath = Path.Combine(_tempDir, "bundle.zip");
        var exported = await diag.ExportDiagnosticBundleAsync(zipPath, settings);

        Assert.True(File.Exists(exported));
        using var zip = ZipFile.OpenRead(exported);
        Assert.NotNull(zip.GetEntry("system-info.txt"));
        var cfgEntry = zip.GetEntry("config-sanitized.json");
        Assert.NotNull(cfgEntry);
        using (var sr = new StreamReader(cfgEntry!.Open()))
        {
            var cfgText = await sr.ReadToEndAsync();
            Assert.DoesNotContain("super-secret-web-api-key", cfgText, StringComparison.Ordinal);
            Assert.DoesNotContain("super-secret-debrid-key", cfgText, StringComparison.Ordinal);
            Assert.Contains("***REDACTED***", cfgText, StringComparison.Ordinal);
        }

        var logEntry = zip.GetEntry("logs/justdownit-20261209.log");
        Assert.NotNull(logEntry);
        using (var sr = new StreamReader(logEntry!.Open()))
        {
            var logText = await sr.ReadToEndAsync();
            Assert.DoesNotContain("c_user=99999", logText, StringComparison.Ordinal);
            Assert.Contains("***REDACTED***", logText, StringComparison.Ordinal);
        }

        var issueUrl = diag.BuildGitHubBugReportUrl("Facebook story error", tail);
        Assert.StartsWith("https://github.com/longtygu/JustDownIt/issues/new?", issueUrl, StringComparison.Ordinal);
        Assert.DoesNotContain("c_user=99999", issueUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void FacebookDirectCdnStream_RoutesToDirectDownload_AndLoginRedirectHasActionableHint()
    {
        var fbCdnUri = new Uri("https://video-hkg4-1.xx.fbcdn.net/v/t42.1790-2/123456_n.mp4?efg=abc&oh=xyz");
        Assert.False(NamedPipeIpcServer.IsMediaPlatformOrStreamUrl(fbCdnUri, "video", "video/mp4"));

        var fbReelUri = new Uri("https://www.facebook.com/reel/1445366010889138");
        Assert.True(NamedPipeIpcServer.IsMediaPlatformOrStreamUrl(fbReelUri, null, null));

        var errMsg = YtDlpMediaEngine.ExtractCleanErrorMessage(
            "ERROR: Unsupported URL: https://www.facebook.com/login.php?next=https%3A%2F%2Fwww.facebook.com%2Fstories%2F123",
            1);
        Assert.Contains("fbcdn.net", errMsg, StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractQuotedOutputPath(string args)
    {
        var lastQuote = args.LastIndexOf('"');
        var prevQuote = args.LastIndexOf('"', lastQuote - 1);
        return args[(prevQuote + 1)..lastQuote];
    }

    private sealed class FakeMediaEngine : IMediaEngine
    {
        public bool IsYtDlpAvailable => true;
        public bool IsFfmpegAvailable => true;
        public Task<MediaInfo> ProbeFormatsAsync(string url, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<MediaInfo> ProbeFormatsAsync(string url, string? cookies, string? referer, string? userAgent, CancellationToken ct = default) => throw new NotImplementedException();
        public Task<DownloadItem> DownloadMediaAsync(MediaDownloadRequest request, IProgress<MediaProgressUpdate>? progress = null, CancellationToken ct = default) => throw new NotImplementedException();
        public string BuildDownloadArguments(MediaDownloadRequest request, string? ffmpegDirectory = null) => string.Empty;
    }
}
