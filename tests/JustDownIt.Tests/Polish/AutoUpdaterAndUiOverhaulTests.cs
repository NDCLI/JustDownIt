using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using JustDownIt.Core.Models;
using JustDownIt.Core.Updates;
using JustDownIt.Desktop.Resources;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class AutoUpdaterAndUiOverhaulTests : IDisposable
{
    private readonly string _tempDir;

    public AutoUpdaterAndUiOverhaulTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_Updater_" + Guid.NewGuid().ToString("N"));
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
    public void ParseLatestReleaseJson_SelectsPortableZipAndDetectsNewerVersion()
    {
        const string json = """
        {
          "tag_name": "v1.2.0",
          "name": "JustDownIt v1.2.0",
          "body": "- 5 operating modes\n- Auto-updater",
          "html_url": "https://github.com/longtygu/JustDownIt/releases/tag/v1.2.0",
          "assets": [
            {
              "name": "JustDownIt-extension.zip",
              "browser_download_url": "https://github.com/longtygu/JustDownIt/releases/download/v1.2.0/JustDownIt-extension.zip",
              "size": 10000
            },
            {
              "name": "JustDownIt-v1.2.0-win-x64-portable.zip",
              "browser_download_url": "https://github.com/longtygu/JustDownIt/releases/download/v1.2.0/JustDownIt-v1.2.0-win-x64-portable.zip",
              "size": 42000000,
              "digest": "sha256:ABCDEF"
            },
            {
              "name": "JustDownIt-v1.2.0-win-x64-portable.zip.sha256",
              "browser_download_url": "https://github.com/longtygu/JustDownIt/releases/download/v1.2.0/JustDownIt-v1.2.0-win-x64-portable.zip.sha256",
              "size": 128
            }
          ]
        }
        """;

        var info = GitHubAppUpdater.ParseLatestReleaseJson(json, "0.1.0");
        Assert.True(info.IsUpdateAvailable);
        Assert.Equal("1.2.0", info.LatestVersion);
        Assert.Equal("JustDownIt-v1.2.0-win-x64-portable.zip", info.AssetName);
        Assert.Equal("sha256:ABCDEF", info.ExpectedSha256);

        var sameVer = GitHubAppUpdater.ParseLatestReleaseJson(json, "1.2.0");
        Assert.False(sameVer.IsUpdateAvailable);

        Assert.True(GitHubAppUpdater.CompareVersions("1.2.0", "1.2.0-beta.1") > 0);
        Assert.True(GitHubAppUpdater.CompareVersions("2.0.0", "1.9.9") > 0);
    }

    [Fact]
    public async Task GitHubAppUpdater_Handles404Gracefully_AndStagesPortableZipUpdateWithSha256()
    {
        // 1. 404 (no releases published yet)
        using var notFoundClient = new HttpClient(new StubHandler(request =>
        {
            Assert.Equal("https://api.github.com/repos/NDCLI/JustDownIt/releases/latest", request.RequestUri?.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        using var notFoundUpdater = new GitHubAppUpdater(NullLogger<GitHubAppUpdater>.Instance, notFoundClient, "0.1.0", _tempDir);
        var noRel = await notFoundUpdater.CheckForUpdateAsync();
        Assert.False(noRel.IsUpdateAvailable);
        Assert.Equal("https://github.com/NDCLI/JustDownIt/releases", noRel.ReleasePageUrl);
        Assert.Contains("No GitHub releases", noRel.StatusMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Real portable ZIP asset + SHA-256 verification + PowerShell handoff script generation
        var payloadDir = Path.Combine(_tempDir, "payload");
        Directory.CreateDirectory(payloadDir);
        await File.WriteAllTextAsync(Path.Combine(payloadDir, "JustDownIt.exe"), "new-binary");
        var zipPath = Path.Combine(_tempDir, "JustDownIt-v1.1.0-win-x64-portable.zip");
        ZipFile.CreateFromDirectory(payloadDir, zipPath);
        var zipBytes = await File.ReadAllBytesAsync(zipPath);
        var sha256Hex = Convert.ToHexString(SHA256.HashData(zipBytes));

        string? launchedScriptPath = null;
        var shutdownRequested = false;

        using var downloadClient = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(zipBytes)
        }));

        using var updater = new GitHubAppUpdater(
            NullLogger<GitHubAppUpdater>.Instance,
            downloadClient,
            currentVersionOverride: "0.1.0",
            installDirectory: _tempDir,
            processLauncher: (scriptPath, _) =>
            {
                launchedScriptPath = scriptPath;
                return true;
            });

        var updateInfo = new AppUpdateInfo(
            CurrentVersion: "0.1.0",
            LatestVersion: "1.1.0",
            IsUpdateAvailable: true,
            ReleaseTitle: "v1.1.0",
            ReleaseNotes: "Notes",
            ReleasePageUrl: "https://github.com/longtygu/JustDownIt/releases/tag/v1.1.0",
            DownloadUrl: "https://github.com/longtygu/JustDownIt/releases/download/v1.1.0/JustDownIt-v1.1.0-win-x64-portable.zip",
            AssetName: "JustDownIt-v1.1.0-win-x64-portable.zip",
            AssetSizeBytes: zipBytes.Length,
            ExpectedSha256: "sha256:" + sha256Hex,
            StatusMessage: "Available");

        var result = await updater.DownloadAndInstallAsync(
            updateInfo,
            progress: null,
            requestAppShutdown: () => shutdownRequested = true);

        Assert.True(result.Succeeded);
        Assert.True(result.RestartScheduled);
        Assert.True(shutdownRequested);
        Assert.NotNull(launchedScriptPath);
        Assert.True(File.Exists(launchedScriptPath));

        var scriptText = await File.ReadAllTextAsync(launchedScriptPath!);
        Assert.Contains("config.json", scriptText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("justdownit.db", scriptText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Start-Process", scriptText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DownloadRowViewModelAndConverters_ProvideRichDetailsAndSegmentState()
    {
        var item = new DownloadItem
        {
            Id = "dl-detail-1",
            Url = "https://dl.google.com/releases/video-final.mp4",
            OriginalUrl = "https://dl.google.com/releases/video-final.mp4",
            Filename = "video-final.mp4",
            SaveDirectory = @"C:\Downloads\JustDownIt",
            FinalPath = @"C:\Downloads\JustDownIt\video-final.mp4",
            TempPath = @"C:\Downloads\JustDownIt\video-final.mp4.jdi.part",
            Category = "Video",
            Protocol = DownloadProtocol.Http,
            Status = DownloadStatus.Downloading,
            TotalBytes = 100 * 1024 * 1024,
            DownloadedBytes = 50 * 1024 * 1024
        };

        var row = new DownloadRowViewModel(item);
        Assert.Equal("dl.google.com · Http · Video", row.SourceDisplay);
        Assert.Equal(@"C:\Downloads\JustDownIt", row.SaveDirectory);
        Assert.Equal("50.0%", row.ProgressDisplay);
        Assert.False(row.HasChunks);

        row.ApplyPersistedChunks(
        [
            new DownloadChunk { ChunkIndex = 0, StartOffset = 0, EndOffset = 999, CurrentOffset = 1000, State = ChunkState.Completed },
            new DownloadChunk { ChunkIndex = 1, StartOffset = 1000, EndOffset = 1999, CurrentOffset = 1500, State = ChunkState.Active }
        ]);

        Assert.True(row.HasChunks);
        Assert.Equal("1 / 2", row.ChunksSummary);
        Assert.Equal("#1", row.Chunks[0].ChunkLabel);
        Assert.Equal("100%", row.Chunks[0].PercentDisplay);
        Assert.Equal("50%", row.Chunks[1].PercentDisplay);

        var converter = new NullToVisibilityConverter();
        Assert.Equal(Visibility.Visible, converter.Convert(row, typeof(Visibility), null, CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Collapsed, converter.Convert(row, typeof(Visibility), "Invert", CultureInfo.InvariantCulture));
        Assert.Equal(Visibility.Visible, converter.Convert(null, typeof(Visibility), "Invert", CultureInfo.InvariantCulture));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(_responder(request));
    }
}
