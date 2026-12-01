using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Xunit;

namespace JustDownIt.Tests.Milestone3;

public sealed class DesktopViewModelTests : IDisposable
{
    private readonly string _tempDir;

    public DesktopViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_VmTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private sealed class StubDownloadEngine : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated;
        public bool IsIdleTimerRunning => false;
        public List<DownloadRequest> Enqueued { get; } = [];
        public List<string> PausedIds { get; } = [];
        public List<string> ResumedIds { get; } = [];

        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
        {
            Enqueued.Add(request);
            return Task.FromResult(new DownloadItem { Id = "dl-new", Url = request.Url, Filename = "new.bin" });
        }

        public Task StartAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, CancellationToken ct = default)
        {
            PausedIds.Add(downloadId);
            return Task.CompletedTask;
        }

        public Task ResumeAsync(string downloadId, CancellationToken ct = default)
        {
            ResumedIds.Add(downloadId);
            return Task.CompletedTask;
        }

        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void RaiseSnapshot(EngineSnapshot snap) => SnapshotUpdated?.Invoke(this, snap);
    }

    private sealed class StubDownloadRepo : IDownloadRepository
    {
        public List<DownloadItem> Items { get; } = [];
        public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default) => Task.FromResult(Items.Find(i => i.Id == id));
        public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadItem>>(Items);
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
        public Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DownloadQueue>>([new DownloadQueue { Id = "main", Name = "Main Queue", IsDefault = true }]);
        public Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string queueId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubEcoPower : IEcoPowerService
    {
        public PowerProfile CurrentProfile => PowerProfile.AcPower;
        public EcoPolicy CurrentPolicy => new(PowerProfile.AcPower, 8, 1_048_576, 300, true, false);
        public bool IsBackgroundMode { get; private set; }
        public int ActiveDownloadCount => 0;
        public event EventHandler<EcoPolicy>? PolicyChanged { add { } remove { } }
        public EcoPolicy GetEffectivePolicy(int requestedConnections) => CurrentPolicy;
        public void SetActiveDownloadCount(int activeCount) { }
        public void SetBackgroundMode(bool isBackground) => IsBackgroundMode = isBackground;
        public void RefreshPowerStatus() { }
        public void Dispose() { }
    }

    private sealed class StubClipboard : IClipboardMonitorService
    {
        public bool IsMonitoring { get; private set; }
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected { add { } remove { } }
        public void Start() => IsMonitoring = true;
        public void Stop() => IsMonitoring = false;
        public void Dispose() { }
    }

    private sealed class StubNavigator : IWindowNavigator
    {
        public bool MainShown { get; private set; }
        public void ShowMainWindow() => MainShown = true;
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

    private sealed class StubNotifications : INotificationService
    {
        public void ShowDownloadCompleted(string filename, string finalPath) { }
        public void ShowDownloadFailed(string filename, string errorMessage) { }
    }

    private sealed class StubStartupRegistry : IStartupRegistryService
    {
        public bool Enabled { get; private set; }
        public bool IsEnabled() => Enabled;
        public void SetEnabled(bool enable, string executablePath) => Enabled = enable;
    }

    [Fact]
    public async Task MainViewModel_FiltersUpdatesMiniWidgetAndUnloadsVisualsOnTrayHide()
    {
        var engine = new StubDownloadEngine();
        var repo = new StubDownloadRepo();
        repo.Items.AddRange(
        [
            new DownloadItem { Id = "1", Filename = "ubuntu.iso", Url = "https://ubuntu.com/ubuntu.iso", Category = "Programs", QueueId = "main", Status = DownloadStatus.Downloading, TotalBytes = 1000, DownloadedBytes = 500 },
            new DownloadItem { Id = "2", Filename = "track.flac", Url = "https://music.example/track.flac", Category = "Audio", QueueId = "night", Status = DownloadStatus.Completed, TotalBytes = 500, DownloadedBytes = 500 }
        ]);

        var eco = new StubEcoPower();
        var navigator = new StubNavigator();
        var miniVm = new MiniWidgetViewModel(engine, navigator);
        var settings = new PortableSettings();

        using var vm = new MainViewModel(
            engine,
            repo,
            new StubQueueRepo(),
            eco,
            new StubClipboard(),
            settings,
            navigator,
            new StubNotifications(),
            miniVm,
            static a => a());

        await vm.LoadAsync();
        Assert.Equal(2, vm.FilteredDownloads.Count);

        vm.SearchQuery = "ubuntu";
        Assert.Single(vm.FilteredDownloads);
        Assert.Equal("1", vm.FilteredDownloads[0].Id);

        vm.SearchQuery = string.Empty;
        vm.SelectedStatusFilter = "Completed";
        Assert.Single(vm.FilteredDownloads);
        Assert.Equal("2", vm.FilteredDownloads[0].Id);

        vm.SelectedStatusFilter = "All";
        vm.ApplySnapshotOnUi(new EngineSnapshot(
            1,
            2048,
            [
                new DownloadProgressSnapshot(
                    "1",
                    "ubuntu.iso",
                    DownloadStatus.Downloading,
                    1000,
                    750,
                    2048,
                    TimeSpan.FromSeconds(1),
                    4,
                    0,
                    [new ChunkSnapshot(0, 0, 999, 750, ChunkState.Active)])
            ]));

        Assert.Equal("2.0 KB/s", vm.AggregateSpeedDisplay);
        Assert.Equal(1, miniVm.ActiveCount);
        Assert.NotEmpty(vm.SpeedGraphPoints);

        vm.HandleWindowHiddenToTray();
        Assert.True(eco.IsBackgroundMode);
        Assert.Empty(vm.SpeedGraphPoints);

        miniVm.ToggleFlyoutCommand.Execute(null);
        Assert.True(miniVm.IsFlyoutOpen);
        miniVm.OpenMainWindowCommand.Execute(null);
        Assert.True(navigator.MainShown);
        Assert.False(miniVm.IsFlyoutOpen);
    }

    [Fact]
    public async Task AddDownloadViewModel_ValidatesAndEnqueuesRequest()
    {
        var engine = new StubDownloadEngine();
        var settings = new PortableSettings { DefaultDownloadDirectory = _tempDir, DefaultMaxConnections = 8 };
        var vm = new AddDownloadViewModel(engine, settings)
        {
            Url = "invalid-url"
        };

        await vm.ConfirmCommand.ExecuteAsync(null);
        Assert.NotNull(vm.ValidationError);
        Assert.Empty(engine.Enqueued);

        var closed = false;
        vm.CloseRequested += (_, accepted) => closed = accepted;
        vm.Url = "https://example.com/archive.zip";
        vm.MaxConnections = 16;
        vm.SpeedLimitKbps = 500;
        await vm.ConfirmCommand.ExecuteAsync(null);

        Assert.Null(vm.ValidationError);
        Assert.True(closed);
        Assert.Single(engine.Enqueued);
        Assert.Equal(16, engine.Enqueued[0].MaxConnections);
        Assert.Equal(500 * 1024L, engine.Enqueued[0].SpeedLimitBps);
    }

    [Fact]
    public async Task SettingsViewModel_SavesPortableConfigAndUpdatesLimiter()
    {
        var settings = new PortableSettings { DefaultDownloadDirectory = _tempDir };
        var store = new PortableSettingsStore(Path.Combine(_tempDir, "config.json"));
        var limiter = new TokenBucketBandwidthLimiter();
        var vm = new SettingsViewModel(
            settings,
            store,
            limiter,
            new ThemeManagerService(),
            new StubStartupRegistry(),
            new StubClipboard())
        {
            GlobalSpeedLimitKbps = 1024,
            DefaultMaxConnections = 12,
            EnableMiniWidget = false
        };

        await vm.SaveCommand.ExecuteAsync(null);

        Assert.Equal(1024 * 1024L, limiter.GlobalLimitBytesPerSecond);
        Assert.Equal(12, settings.DefaultMaxConnections);
        Assert.False(settings.EnableMiniWidget);
        Assert.True(File.Exists(store.ConfigPath));
    }
}
