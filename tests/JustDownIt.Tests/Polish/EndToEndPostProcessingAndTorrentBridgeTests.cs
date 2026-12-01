using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using JustDownIt.Tests.Milestone1;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class EndToEndPostProcessingAndTorrentBridgeTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private SqliteConnectionFactory _connectionFactory = null!;
    private DownloadRepository _downloadRepo = null!;
    private QueueRepository _queueRepo = null!;
    private CategoryRuleRepository _ruleRepo = null!;

    public EndToEndPostProcessingAndTorrentBridgeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_PolishTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "justdownit.db");
    }

    public async Task InitializeAsync()
    {
        _connectionFactory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(_connectionFactory).MigrateAsync();
        _downloadRepo = new DownloadRepository(_connectionFactory);
        _queueRepo = new QueueRepository(_connectionFactory);
        _ruleRepo = new CategoryRuleRepository(_connectionFactory);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task DownloadEngine_ExecutesPostProcessor_MovesAndExtractsZipArchive()
    {
        byte[] zipBytes;
        using (var ms = new MemoryStream())
        {
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry("docs/hello.txt");
                await using var entryStream = entry.Open();
                var textBytes = Encoding.UTF8.GetBytes("hello from justdownit postprocessor");
                await entryStream.WriteAsync(textBytes);
            }

            zipBytes = ms.ToArray();
        }

        await using var server = await TestHttpServer.StartWithPayloadAsync(zipBytes);
        var downloadDir = Path.Combine(_tempDir, "downloads");
        var moveDir = Path.Combine(_tempDir, "moved");

        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = downloadDir,
            AutoMoveCompletedDirectory = moveDir,
            AutoExtractArchives = true,
            ScanWithWindowsDefender = false
        };

        var postProcessor = new PostProcessor(NullLogger<PostProcessor>.Instance);
        await using var engine = new DownloadEngine(
            _downloadRepo,
            [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)],
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            settings,
            NullLogger<DownloadEngine>.Instance,
            ecoPowerService: null,
            postProcessor: postProcessor);

        var enqueued = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/bundle.zip",
            SaveDirectory = downloadDir,
            Filename = "bundle.zip",
            AutoStart = true
        });

        var completed = await WaitForTerminalAsync(enqueued.Id);

        Assert.Equal(DownloadStatus.Completed, completed.Status);
        Assert.StartsWith(Path.GetFullPath(moveDir), completed.FinalPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(completed.FinalPath));

        Assert.Equal("bundle.zip", completed.Filename);
        var extractedHello = Path.Combine(moveDir, "bundle", "docs", "hello.txt");
        Assert.True(File.Exists(extractedHello));
        Assert.Equal("hello from justdownit postprocessor", await File.ReadAllTextAsync(extractedHello));
    }

    [Fact]
    public async Task DownloadEngine_PostProcessor_FailsDownloadWhenDefenderFlagsThreat()
    {
        await using var server = await TestHttpServer.StartAsync(32 * 1024);
        var downloadDir = Path.Combine(_tempDir, "dl_scan");

        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = downloadDir,
            ScanWithWindowsDefender = true,
            AutoExtractArchives = false
        };

        var postProcessor = new PostProcessor(
            NullLogger<PostProcessor>.Instance,
            processRunner: (_, _, _) => Task.FromResult(2),
            defenderPathResolver: () => "MpCmdRun.exe");

        await using var engine = new DownloadEngine(
            _downloadRepo,
            [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)],
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            settings,
            NullLogger<DownloadEngine>.Instance,
            ecoPowerService: null,
            postProcessor: postProcessor);

        var enqueued = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = $"{server.BaseUrl}/suspect.bin",
            SaveDirectory = downloadDir,
            Filename = "suspect.bin",
            AutoStart = true
        });

        var failed = await WaitForTerminalAsync(enqueued.Id);

        Assert.Equal(DownloadStatus.Failed, failed.Status);
        Assert.NotNull(failed.ErrorMessage);
        Assert.Contains("Windows Defender", failed.ErrorMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MainViewModel_BridgesTorrentEngine_LiveProgressAndCommands()
    {
        var torrentItem = new DownloadItem
        {
            Id = "tor-1",
            Url = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567",
            Filename = "ubuntu.iso",
            FinalPath = Path.Combine(_tempDir, "ubuntu.iso"),
            TempPath = Path.Combine(_tempDir, "ubuntu.iso"),
            Category = "Torrents",
            QueueId = "main",
            Protocol = DownloadProtocol.Torrent,
            Status = DownloadStatus.Downloading,
            TotalBytes = 10_000,
            DownloadedBytes = 1_000
        };
        await _downloadRepo.UpsertAsync(torrentItem);

        await using var engine = new DownloadEngine(
            _downloadRepo,
            [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)],
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            new PortableSettings(),
            NullLogger<DownloadEngine>.Instance);

        var stubTorrent = new StubTorrentEngine();
        using var ecoPower = new StubEcoPowerService();
        using var clipboard = new StubClipboardMonitorService();
        var navigator = new StubNavigator();
        var miniVm = new MiniWidgetViewModel(engine, navigator);
        using var mainVm = new MainViewModel(
            engine,
            _downloadRepo,
            _queueRepo,
            ecoPower,
            clipboard,
            new PortableSettings(),
            navigator,
            new StubNotificationService(),
            miniVm,
            action => action(),
            stubTorrent,
            localizationService: new StubEnglishLocalization());

        await mainVm.LoadAsync();

        Assert.True(mainVm.Queues.Count >= 2);
        Assert.Equal("All", mainVm.Queues[0].Id);
        Assert.Equal("All Queues", mainVm.Queues[0].Name);

        mainVm.SelectedDownload = mainVm.FilteredDownloads[0];

        stubTorrent.RaiseProgress(new TorrentProgressSnapshot(
            "tor-1",
            "ubuntu.iso",
            "0123456789abcdef",
            DownloadStatus.Downloading,
            55.0,
            10_000,
            5_500,
            500,
            2_048,
            128,
            12,
            8,
            0.05,
            1.0));

        Assert.Equal(5_500, mainVm.SelectedDownload.DownloadedBytes);
        Assert.Equal(2_048, mainVm.SelectedDownload.SpeedBytesPerSecond);
        Assert.Equal(20, mainVm.SelectedDownload.ActiveConnections);

        await mainVm.PauseSelectedCommand.ExecuteAsync(null);
        await mainVm.StartSelectedCommand.ExecuteAsync(null);
        await mainVm.RemoveSelectedCommand.ExecuteAsync(null);

        Assert.Contains("tor-1", stubTorrent.PausedIds);
        Assert.Contains("tor-1", stubTorrent.ResumedIds);
        Assert.Contains("tor-1", stubTorrent.RemovedIds);
    }

    [Fact]
    public async Task AddDownloadViewModel_AutoCategorizesUrl_AndRespectsManualSaveDirectory()
    {
        await using var engine = new DownloadEngine(
            _downloadRepo,
            [new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance)],
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir },
            NullLogger<DownloadEngine>.Instance);

        var categorization = new CategorizationService(_ruleRepo);
        var settings = new PortableSettings { DefaultDownloadDirectory = _tempDir };
        var vm = new AddDownloadViewModel(engine, settings, categorization);

        await vm.AutoCategorizeAsync(new Uri("https://releases.example.com/archive.zip"));
        Assert.Equal("Archives", vm.Category);
        Assert.Equal(Path.Combine(_tempDir, "Archives"), vm.SaveDirectory);

        var customDir = Path.Combine(_tempDir, "ManualFolder");
        vm.SaveDirectory = customDir;

        await vm.AutoCategorizeAsync(new Uri("https://media.example.com/clip.mp4"));
        Assert.Equal("Video", vm.Category);
        Assert.Equal(customDir, vm.SaveDirectory);
    }

    private async Task<DownloadItem> WaitForTerminalAsync(string downloadId, int timeoutMs = 20_000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var item = await _downloadRepo.GetByIdAsync(downloadId);
            if (item is not null &&
                item.Status is DownloadStatus.Completed or DownloadStatus.Failed or DownloadStatus.Canceled)
            {
                return item;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Download {downloadId} did not finish within {timeoutMs} ms.");
    }

    private sealed class StubTorrentEngine : ITorrentEngine
    {
        public event EventHandler<TorrentProgressSnapshot>? TorrentProgressUpdated;
        public bool IsEngineRunning => true;
        public List<string> PausedIds { get; } = [];
        public List<string> ResumedIds { get; } = [];
        public List<string> RemovedIds { get; } = [];

        public void RaiseProgress(TorrentProgressSnapshot snapshot) => TorrentProgressUpdated?.Invoke(this, snapshot);

        public Task<TorrentMetadata> InspectAsync(string sourcePathOrMagnet, CancellationToken ct = default)
            => Task.FromResult(new TorrentMetadata(sourcePathOrMagnet, true, "test", "abc", 100, []));

        public Task<DownloadItem> StartTorrentAsync(TorrentStartRequest request, CancellationToken ct = default)
            => Task.FromResult(new DownloadItem { Id = "tor-1", Protocol = DownloadProtocol.Torrent });

        public Task PauseTorrentAsync(string downloadId, CancellationToken ct = default)
        {
            PausedIds.Add(downloadId);
            return Task.CompletedTask;
        }

        public Task ResumeTorrentAsync(string downloadId, CancellationToken ct = default)
        {
            ResumedIds.Add(downloadId);
            return Task.CompletedTask;
        }

        public Task StopAndRemoveTorrentAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default)
        {
            RemovedIds.Add(downloadId);
            return Task.CompletedTask;
        }

        public IReadOnlyList<TorrentProgressSnapshot> GetActiveTorrents() => [];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubEcoPowerService : IEcoPowerService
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

    private sealed class StubClipboardMonitorService : IClipboardMonitorService
    {
        public bool IsMonitoring => false;
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class StubNavigator : IWindowNavigator
    {
        public void ShowMainWindow() { }
        public void ShowAddDownloadDialog(string? prefilledUrl = null) { }
        public void ShowMediaDownloadDialog(string? prefilledUrl = null) { }
        public void ShowTorrentSelectionDialog(string? prefilledSource = null) { }
        public void ShowBatchDownloadDialog() { }
        public void ShowQueueManagerWindow() { }
        public void ShowCategoryRulesWindow() { }
        public void ShowPowerCountdownDialog(PostCompletionAction action) { }
        public void ShowSettingsWindow() { }
        public void ShowTaskDetailsWindow(string downloadId) { }
        public void ShowBrowserDownloadPopup(JustDownIt.Desktop.Services.BrowserDownloadInterceptedEventArgs args) { }
        public void SetMiniWidgetVisible(bool visible) { }
        public void SetDropZoneVisible(bool visible) { }
        public void CloseAuxiliaryWindows() { }
        public void RequestExitApplication() { }
        public void OpenFile(string filePath) { }
        public void OpenContainingFolder(string filePath) { }
    }

    private sealed class StubNotificationService : INotificationService
    {
        public void ShowDownloadCompleted(string filename, string finalPath) { }
        public void ShowDownloadFailed(string filename, string errorMessage) { }
    }

    private sealed class StubEnglishLocalization : JustDownIt.Desktop.Localization.ILocalizationService
    {
        public string CurrentLanguageCode => "en";
        public string EffectiveLanguage => "en";
        public System.Globalization.CultureInfo Culture => System.Globalization.CultureInfo.GetCultureInfo("en-US");
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public event EventHandler? LanguageChanged { add { } remove { } }
        public string this[string key] => Get(key);
        public string Get(string key) => JustDownIt.Desktop.Localization.LocalizationManager.EnglishStrings.TryGetValue(key, out var val) ? val : key;
        public string Format(string key, params object[] args) => string.Format(Culture, Get(key), args);
        public void SetLanguage(string? languageCode) { }
    }
}
