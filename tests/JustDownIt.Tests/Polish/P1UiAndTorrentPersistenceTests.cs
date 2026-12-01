using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Core.Torrent;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Desktop;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using JustDownIt.Desktop.Views;
using Microsoft.Extensions.Logging.Abstractions;
using MonoTorrent;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class P1UiAndTorrentPersistenceTests : IDisposable
{
    private readonly string _tempDir;

    public P1UiAndTorrentPersistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_P1_" + Guid.NewGuid().ToString("N"));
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
    public void AllPrimaryAndSecondaryWindows_InheritAppFluentWindowForUniformBlurAndTheme()
    {
        var windowTypes = new[]
        {
            typeof(MainWindow),
            typeof(SettingsWindow),
            typeof(BrowserDownloadPopupWindow),
            typeof(AddDownloadDialog),
            typeof(BatchDownloadDialog),
            typeof(MediaDownloadDialog),
            typeof(TorrentSelectionDialog),
            typeof(QueueManagerWindow),
            typeof(CategoryRulesWindow),
            typeof(TaskDetailsWindow),
            typeof(PowerCountdownDialog)
        };

        foreach (var type in windowTypes)
        {
            Assert.True(
                typeof(AppFluentWindow).IsAssignableFrom(type),
                $"Window '{type.Name}' must inherit AppFluentWindow to support unified blur and theme chrome.");
        }
    }

    [Fact]
    public async Task MonoTorrentEngine_InitializeNormalizesInterruptedTorrents_AndResumeRehydratesAfterRestart()
    {
        var sourceDir = Path.Combine(_tempDir, "RehydrateRelease");
        Directory.CreateDirectory(sourceDir);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "part1.bin"), new byte[16_384]);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "part2.bin"), new byte[8_192]);

        var torrentPath = Path.Combine(_tempDir, "rehydrate.torrent");
        var creator = new TorrentCreator();
        creator.Announces.Add(["http://127.0.0.1:1/announce"]);
        await creator.CreateAsync(new TorrentFileSource(sourceDir), torrentPath);

        var dbPath = Path.Combine(_tempDir, "torrent_rehydrate.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();
        var repo = new DownloadRepository(factory);

        await using var engine = new MonoTorrentEngine(repo, NullLogger<MonoTorrentEngine>.Instance);
        var meta = await engine.InspectAsync(torrentPath);

        var saveDir = Path.Combine(_tempDir, "Downloads");
        Directory.CreateDirectory(saveDir);
        var now = DateTimeOffset.UtcNow;
        var persistedItem = new DownloadItem
        {
            Id = "tor-restart-1",
            Url = torrentPath,
            OriginalUrl = torrentPath,
            Filename = meta.Name,
            SaveDirectory = saveDir,
            FinalPath = Path.Combine(saveDir, meta.Name),
            TempPath = saveDir,
            Protocol = DownloadProtocol.Torrent,
            Status = DownloadStatus.Downloading, // Simulated app restart while downloading
            Category = "Torrents",
            TotalBytes = meta.TotalBytes,
            TorrentInfoHash = meta.InfoHash,
            TorrentSelectedFilesJson = "[0]",
            ShareRatioLimit = 1.5,
            UploadLimitBps = 512_000,
            CreatedAt = now,
            UpdatedAt = now
        };
        await repo.UpsertAsync(persistedItem);

        // 1. InitializeAsync normalizes interrupted torrents to Paused without eagerly spinning up MonoTorrent sockets.
        await engine.InitializeAsync();
        Assert.False(engine.IsEngineRunning);

        var afterInit = await repo.GetByIdAsync(persistedItem.Id);
        Assert.NotNull(afterInit);
        Assert.Equal(DownloadStatus.Paused, afterInit.Status);

        // 2. Resuming after restart transparently re-hydrates the session from SQLite and starts it.
        await engine.ResumeTorrentAsync(persistedItem.Id);
        Assert.True(engine.IsEngineRunning);
        Assert.Contains(engine.GetActiveTorrents(), t => t.DownloadId == persistedItem.Id);

        var afterResume = await repo.GetByIdAsync(persistedItem.Id);
        Assert.NotNull(afterResume);
        Assert.Equal(DownloadStatus.Downloading, afterResume.Status);

        // 3. Clean stop & remove tears down session and updates status.
        await engine.StopAndRemoveTorrentAsync(persistedItem.Id, deleteFiles: false);
        Assert.DoesNotContain(engine.GetActiveTorrents(), t => t.DownloadId == persistedItem.Id);

        var afterStop = await repo.GetByIdAsync(persistedItem.Id);
        Assert.NotNull(afterStop);
        Assert.Equal(DownloadStatus.Canceled, afterStop.Status);
    }

    [Fact]
    public async Task MonoTorrentEngine_StopAndRemovePersistedTorrentWithoutActiveSession_UpdatesDbAndCleansFile()
    {
        var dbPath = Path.Combine(_tempDir, "torrent_cleanup.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();
        var repo = new DownloadRepository(factory);

        var saveDir = Path.Combine(_tempDir, "TorSaves");
        Directory.CreateDirectory(saveDir);
        var downloadedFile = Path.Combine(saveDir, "partial.iso");
        await File.WriteAllBytesAsync(downloadedFile, new byte[1024]);

        var now = DateTimeOffset.UtcNow;
        var item = new DownloadItem
        {
            Id = "tor-inactive-1",
            Url = "magnet:?xt=urn:btih:0123456789ABCDEF0123456789ABCDEF01234567&dn=partial.iso",
            OriginalUrl = "magnet:?xt=urn:btih:0123456789ABCDEF0123456789ABCDEF01234567&dn=partial.iso",
            Filename = "partial.iso",
            SaveDirectory = saveDir,
            FinalPath = downloadedFile,
            TempPath = saveDir,
            Protocol = DownloadProtocol.Torrent,
            Status = DownloadStatus.Paused,
            Category = "Torrents",
            TorrentInfoHash = "0123456789ABCDEF0123456789ABCDEF01234567",
            CreatedAt = now,
            UpdatedAt = now
        };
        await repo.UpsertAsync(item);

        await using var engine = new MonoTorrentEngine(repo, NullLogger<MonoTorrentEngine>.Instance);
        await engine.StopAndRemoveTorrentAsync(item.Id, deleteFiles: true);

        Assert.False(File.Exists(downloadedFile));
        var updated = await repo.GetByIdAsync(item.Id);
        Assert.NotNull(updated);
        Assert.Equal(DownloadStatus.Canceled, updated.Status);
    }

    [Fact]
    public void MainViewModel_AdaptSidebarToViewportHeight_CollapsesOnCompactAndRespectsUserOverride()
    {
        var engine = new StubEngine();
        var nav = new StubNavigator();
        var vm = new MainViewModel(
            engine,
            new StubDownloadRepo(),
            new StubQueueRepo(),
            new StubEco(),
            new StubClipboard(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir },
            nav,
            new StubNotifications(),
            new MiniWidgetViewModel(engine, nav),
            uiDispatcher: static a => a(),
            localizationService: new StubLocalization());

        Assert.True(vm.IsCategoriesExpanded);

        // Compact laptop viewport auto-collapses Categories so Media & Torrent stay visible.
        vm.AdaptSidebarToViewportHeight(720);
        Assert.False(vm.IsCategoriesExpanded);

        // Tall monitor viewport auto-expands Categories.
        vm.AdaptSidebarToViewportHeight(920);
        Assert.True(vm.IsCategoriesExpanded);

        // Once user manually toggles Categories (e.g. collapses it on a tall screen),
        // subsequent resize events respect their choice and do not override it.
        vm.IsCategoriesExpanded = false;
        vm.AdaptSidebarToViewportHeight(960);
        Assert.False(vm.IsCategoriesExpanded);

        vm.IsCategoriesExpanded = true;
        vm.AdaptSidebarToViewportHeight(680);
        Assert.True(vm.IsCategoriesExpanded);

        vm.Dispose();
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

    private sealed class StubQueueRepo : IQueueRepository
    {
        public Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadQueue>>([]);
        public Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string queueId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubClipboard : IClipboardMonitorService
    {
        public bool IsMonitoring { get; private set; }
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected { add { } remove { } }
        public void Start() => IsMonitoring = true;
        public void Stop() => IsMonitoring = false;
        public void Dispose() { }
    }

    private sealed class StubNotifications : INotificationService
    {
        public void ShowDownloadCompleted(string filename, string finalPath) { }
        public void ShowDownloadFailed(string filename, string errorMessage) { }
    }

    private sealed class StubEco : IEcoPowerService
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
        public void ShowBrowserDownloadPopup(BrowserDownloadInterceptedEventArgs args) { }
        public void SetMiniWidgetVisible(bool visible) { }
        public void SetDropZoneVisible(bool visible) { }
        public void CloseAuxiliaryWindows() { }
        public void RequestExitApplication() { }
        public void OpenFile(string filePath) { }
        public void OpenContainingFolder(string filePath) { }
    }

    private sealed class StubLocalization : ILocalizationService
    {
        public string CurrentLanguageCode { get; private set; } = "en";
        public string EffectiveLanguage => "en";
        public CultureInfo Culture => CultureInfo.GetCultureInfo("en-US");
        public event PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public event EventHandler? LanguageChanged { add { } remove { } }
        public string this[string key] => Get(key);
        public string Get(string key) => key;
        public string Format(string key, params object[] args) => key;
        public void SetLanguage(string? languageCode) => CurrentLanguageCode = string.IsNullOrWhiteSpace(languageCode) ? "en" : languageCode;
    }
}
