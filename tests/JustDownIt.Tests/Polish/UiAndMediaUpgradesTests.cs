using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Media;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class UiAndMediaUpgradesTests : IDisposable
{
    private readonly string _tempDir;

    public UiAndMediaUpgradesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "jdi_ui_upg_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch (IOException)
        {
            // Ignore cleanup lock.
        }
    }

    private sealed class EmptyRuleRepo : ICategoryRuleRepository
    {
        public Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CategoryRule>>([]);
        public Task UpsertAsync(CategoryRule rule, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string ruleId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class MirrorFallbackHttpHandler(byte[] validZipPayload) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            RequestedUrls.Add(url);

            // Simulate unexpected EOF transport failure on primary mirror; succeed on secondary mirror!
            if (url.Contains("yt-dlp/FFmpeg-Builds", StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Received an unexpected EOF or 0 bytes from the transport stream.");
            }

            var content = new ByteArrayContent(validZipPayload);
            content.Headers.ContentLength = validZipPayload.Length;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = content
            });
        }
    }

    private static byte[] CreateFakeFfmpegZipBytes()
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("ffmpeg-master-win64/bin/ffmpeg.exe");
            using var s = entry.Open();
            var bytes = new byte[4096];
            Array.Fill(bytes, (byte)'M');
            s.Write(bytes, 0, bytes.Length);
        }

        return ms.ToArray();
    }

    [Fact]
    public async Task MediaToolUpdaterService_FallsBackToSecondMirrorOnUnexpectedEofAndReportsProgress()
    {
        var zipBytes = CreateFakeFfmpegZipBytes();
        using var handler = new MirrorFallbackHttpHandler(zipBytes);
        using var updater = new MediaToolUpdaterService(baseDirectoryOverride: _tempDir, httpHandler: handler);

        var progressReports = new List<MediaToolDownloadProgress>();
        var progress = new Progress<MediaToolDownloadProgress>(p => progressReports.Add(p));

        var result = await updater.UpdateFfmpegAsync(progress);

        Assert.True(result.Success, result.Message);
        Assert.True(File.Exists(Path.Combine(_tempDir, "bin", "ffmpeg.exe")));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("yt-dlp/FFmpeg-Builds", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(handler.RequestedUrls, u => u.Contains("BtbN/FFmpeg-Builds", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(progressReports);
    }

    [Theory]
    [InlineData("ru", "ru", "Движок и настройки")]
    [InlineData("ja", "ja", "エンジンと詳細設定")]
    [InlineData("ko", "ko", "엔진 및 사용자 지정")]
    [InlineData("th", "th", "เอนจิน & ปรับแต่ง")]
    [InlineData("de", "de", "Engine & Anpassung")]
    [InlineData("vi", "vi", "Engine & Tuỳ chỉnh")]
    [InlineData("en", "en", "Engine & Customization")]
    public void LocalizationManager_SupportsAllFiveNewLanguagesAndUpdatedTabNames(
        string inputCode,
        string expectedEffective,
        string expectedDownloadsTab)
    {
        var previous = LocalizationManager.Instance.CurrentLanguageCode;
        try
        {
            Assert.Equal(expectedEffective, LocalizationManager.ResolveEffectiveLanguage(inputCode));
            LocalizationManager.Instance.SetLanguage(inputCode);
            Assert.Equal(expectedDownloadsTab, LocalizationManager.Instance.Get("Settings_Tab_Downloads"));
            Assert.False(LocalizationManager.Instance.Get("Settings_MediaToolsDownloadFfmpeg").StartsWith('['));
            Assert.False(LocalizationManager.Instance.Get("UpdateBanner_Format").StartsWith('['));
        }
        finally
        {
            LocalizationManager.Instance.SetLanguage(previous);
        }
    }

    [Fact]
    public void LocalizationManager_ResolvesSystemCultureForNewLanguages()
    {
        Assert.Equal("ja", LocalizationManager.ResolveEffectiveLanguage("system", CultureInfo.GetCultureInfo("ja-JP")));
        Assert.Equal("ko", LocalizationManager.ResolveEffectiveLanguage("system", CultureInfo.GetCultureInfo("ko-KR")));
        Assert.Equal("ru", LocalizationManager.ResolveEffectiveLanguage("system", CultureInfo.GetCultureInfo("ru-RU")));
        Assert.Equal("th", LocalizationManager.ResolveEffectiveLanguage("system", CultureInfo.GetCultureInfo("th-TH")));
        Assert.Equal("de", LocalizationManager.ResolveEffectiveLanguage("system", CultureInfo.GetCultureInfo("de-DE")));
    }

    [Fact]
    public async Task CategorizationService_UsesPerTypeDefaultFoldersOnlyWhenToggleEnabled()
    {
        var customVideoDir = Path.Combine(_tempDir, "MyVideos");
        var customArchiveDir = Path.Combine(_tempDir, "MyArchives");
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            EnablePerTypeDefaultFolders = false,
            DefaultVideoFolder = customVideoDir,
            DefaultArchivesFolder = customArchiveDir
        };

        var service = new CategorizationService(new EmptyRuleRepo(), settings);

        var disabledRes = await service.ResolveAsync("clip.mp4", new Uri("https://example.com/clip.mp4"), _tempDir);
        Assert.Equal(Path.Combine(_tempDir, "Video"), disabledRes.TargetDirectory);

        settings.EnablePerTypeDefaultFolders = true;
        var enabledVideo = await service.ResolveAsync("clip.mp4", new Uri("https://example.com/clip.mp4"), _tempDir);
        var enabledZip = await service.ResolveAsync("sdk.zip", new Uri("https://example.com/sdk.zip"), _tempDir);

        Assert.Equal(Path.GetFullPath(customVideoDir), enabledVideo.TargetDirectory);
        Assert.Equal(Path.GetFullPath(customArchiveDir), enabledZip.TargetDirectory);
    }

    [Fact]
    public void DownloadRowViewModel_ComputesYouTubeThumbnailAndFileTypeIcons()
    {
        var ytRow = new DownloadRowViewModel(new DownloadItem
        {
            Id = "yt-1",
            Filename = "video.mp4",
            Url = "https://www.youtube.com/watch?v=dQw4w9WgXcQ",
            Category = "Video",
            Protocol = DownloadProtocol.Media
        });
        Assert.True(ytRow.HasThumbnail);
        Assert.Equal("https://i.ytimg.com/vi/dQw4w9WgXcQ/mqdefault.jpg", ytRow.ThumbnailUrl);
        Assert.Equal("YT", ytRow.FileTypeBadgeText);
        Assert.Equal(SymbolRegular.Video24, ytRow.FileTypeSymbol);

        var zipRow = new DownloadRowViewModel(new DownloadItem
        {
            Id = "zip-1",
            Filename = "release.zip",
            Url = "https://cdn.example.com/release.zip",
            Category = "Archives",
            Protocol = DownloadProtocol.Http
        });
        Assert.False(zipRow.HasThumbnail);
        Assert.Equal("ZIP", zipRow.FileTypeBadgeText);
        Assert.Equal(SymbolRegular.FolderZip24, zipRow.FileTypeSymbol);

        var torRow = new DownloadRowViewModel(new DownloadItem
        {
            Id = "tor-1",
            Filename = "ubuntu.iso",
            Url = "magnet:?xt=urn:btih:123456",
            Category = "Torrents",
            Protocol = DownloadProtocol.Torrent
        });
        Assert.Equal("TOR", torRow.FileTypeBadgeText);
        Assert.Equal(SymbolRegular.Globe24, torRow.FileTypeSymbol);
    }
}
