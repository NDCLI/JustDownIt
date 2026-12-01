using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class MarathonAndThreeModeTests : IDisposable
{
    private readonly string _tempDir;

    public MarathonAndThreeModeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_Marathon_" + Guid.NewGuid().ToString("N"));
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
    public void SystemAwakeAndEcoPower_KeepSystemAwakeWhileActive_AndEnforceMarathonPolicy()
    {
        var transitions = new List<bool>();
        using var awake = new Win32SystemAwakeService(state => transitions.Add(state));
        var settings = new PortableSettings
        {
            DefaultMaxConnections = 32,
            PreventSleepWhileDownloading = true
        };
        settings.ApplyPerformanceMode(DownloadPerformanceMode.Marathon);

        using var eco = new EcoPowerService(
            new AcPowerProvider(),
            new NoOpQoS(),
            settings,
            awake);

        Assert.False(awake.IsKeepingSystemAwake);
        Assert.Equal(16, eco.CurrentPolicy.MaxConnectionsPerFile);
        Assert.Equal(4_194_304, eco.CurrentPolicy.FlushBufferSizeBytes);
        Assert.True(eco.CurrentPolicy.PreferEcoQoS);

        eco.SetActiveDownloadCount(2);
        Assert.True(awake.IsKeepingSystemAwake);
        Assert.Equal([true], transitions);

        eco.SetActiveDownloadCount(0);
        Assert.False(awake.IsKeepingSystemAwake);
        Assert.Equal([true, false], transitions);
    }

    [Fact]
    public void HttpProtocolHandler_RespectsThreePerformanceModesAndSharedSocketBudget()
    {
        // Turbo: 48 sockets on single 200 MB file, shared 64-socket budget across 3 concurrent files (~21 each).
        Assert.Equal(48, HttpProtocolHandler.ComputeEffectiveWorkerCount(
            16, 200L * 1024 * 1024, true, true, false, true, DownloadPerformanceMode.Turbo, activeDownloadCount: 1));
        Assert.Equal(21, HttpProtocolHandler.ComputeEffectiveWorkerCount(
            16, 200L * 1024 * 1024, true, true, false, true, DownloadPerformanceMode.Turbo, activeDownloadCount: 3));

        // Balanced: up to 24 sockets/file on single file, shared 48-socket budget across 3 files (16 each).
        Assert.Equal(24, HttpProtocolHandler.ComputeEffectiveWorkerCount(
            32, 200L * 1024 * 1024, true, false, false, true, DownloadPerformanceMode.Balanced, activeDownloadCount: 1));
        Assert.Equal(16, HttpProtocolHandler.ComputeEffectiveWorkerCount(
            32, 200L * 1024 * 1024, true, false, false, true, DownloadPerformanceMode.Balanced, activeDownloadCount: 3));

        // Marathon: steady <= 16 sockets/file (total <= 32 across 2 concurrent files).
        Assert.Equal(16, HttpProtocolHandler.ComputeEffectiveWorkerCount(
            48, 200L * 1024 * 1024, true, true, true, true, DownloadPerformanceMode.Marathon, activeDownloadCount: 1));
        Assert.Equal(16, HttpProtocolHandler.ComputeEffectiveWorkerCount(
            48, 200L * 1024 * 1024, true, true, true, true, DownloadPerformanceMode.Marathon, activeDownloadCount: 2));
    }

    [Fact]
    public async Task QueueManagerAndScheduler_EnforceMarathonMax2Concurrent_DispatchImmediately_AndPruneSqliteLogs()
    {
        var dbPath = Path.Combine(_tempDir, "marathon.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();

        var downloadRepo = new DownloadRepository(factory);
        var queueRepo = new QueueRepository(factory);
        await queueRepo.UpsertAsync(new DownloadQueue { Id = "main", Name = "Main Queue", MaxConcurrent = 5 });

        var now = DateTimeOffset.UtcNow;
        for (var i = 0; i < 6; i++)
        {
            await downloadRepo.UpsertAsync(new DownloadItem
            {
                Id = $"dl-m-{i}",
                Url = $"https://example.com/file{i}.bin",
                OriginalUrl = $"https://example.com/file{i}.bin",
                Filename = $"file{i}.bin",
                SaveDirectory = _tempDir,
                FinalPath = Path.Combine(_tempDir, $"file{i}.bin"),
                TempPath = Path.Combine(_tempDir, $"file{i}.bin.jdi.part"),
                QueueId = "main",
                Status = DownloadStatus.Queued,
                CreatedAt = now.AddSeconds(i),
                UpdatedAt = now
            });
        }

        // Insert 60 logs for dl-m-0, then verify PruneOldLogsAsync keeps only newest 50 + WAL checkpoint succeeds.
        for (var i = 0; i < 60; i++)
        {
            await downloadRepo.AppendLogAsync("dl-m-0", "Info", $"Log entry #{i}");
        }

        await downloadRepo.PruneOldLogsAsync(maxLogsPerDownload: 50);
        await downloadRepo.CheckpointWalAsync();
        var keptLogs = await downloadRepo.GetLogsAsync("dl-m-0", limit: 200);
        Assert.Equal(50, keptLogs.Count);

        // Marathon mode strictly caps active concurrent tasks to 2 even when queue.MaxConcurrent is 5.
        var settings = new PortableSettings();
        settings.ApplyPerformanceMode(DownloadPerformanceMode.Marathon);
        var fakeEngine = new TrackingEngine(downloadRepo);
        using var queueManager = new QueueManager(queueRepo, downloadRepo, fakeEngine, settings);

        await queueManager.DispatchPendingAsync();
        Assert.Equal(2, fakeEngine.StartedIds.Count);
        Assert.Equal(["dl-m-0", "dl-m-1"], fakeEngine.StartedIds);

        // Immediate dispatch via SchedulerService when TaskStateChanged fires (0s wait instead of 30s poll).
        await using var scheduler = new SchedulerService(
            queueManager,
            NullLogger<SchedulerService>.Instance,
            pollInterval: TimeSpan.FromMinutes(10),
            engine: fakeEngine,
            downloadRepository: downloadRepo);
        scheduler.Start();

        await fakeEngine.SimulateCompletedAsync("dl-m-0");
        for (var i = 0; i < 40 && fakeEngine.StartedIds.Count < 3; i++)
        {
            await Task.Delay(50);
        }

        Assert.Contains("dl-m-2", fakeEngine.StartedIds);
        Assert.Equal(3, fakeEngine.StartedIds.Count);

        // Disk space guard rejects astronomically large remaining byte requirement cleanly.
        Assert.False(DownloadEngine.HasSufficientDiskSpace(_tempDir, long.MaxValue / 2, 0, out _));
        Assert.True(DownloadEngine.HasSufficientDiskSpace(_tempDir, 1024, 0, out _));
    }

    [Fact]
    public async Task ThreePositionModeSwitch_PersistsLiveSelectionInMainAndSettingsViewModels()
    {
        var configPath = Path.Combine(_tempDir, "mode_config.json");
        var store = new PortableSettingsStore(configPath);
        var settings = new PortableSettings { DefaultDownloadDirectory = _tempDir };
        var engine = new NoOpEngine();
        var nav = new NoOpNavigator();
        using var eco = new EcoPowerService(new AcPowerProvider(), new NoOpQoS(), settings);

        var mainVm = new MainViewModel(
            engine,
            new NoOpDownloadRepo(),
            new NoOpQueueRepo(),
            eco,
            new NoOpClipboard(),
            settings,
            nav,
            new NoOpNotifications(),
            new MiniWidgetViewModel(engine, nav),
            uiDispatcher: static a => a(),
            localizationService: new StubLocalization(),
            settingsStore: store);

        Assert.True(mainVm.IsTurboMode);

        await mainVm.SetPerformanceModeCommand.ExecuteAsync("Marathon");
        Assert.True(mainVm.IsMarathonMode);
        Assert.False(mainVm.IsTurboMode);
        Assert.Equal(DownloadPerformanceMode.Marathon, settings.PerformanceMode);
        Assert.True(settings.LowImpactPerformanceMode);
        Assert.False(settings.EnableTurboAutoScaling);

        var reloaded = await store.LoadAsync();
        Assert.Equal(DownloadPerformanceMode.Marathon, reloaded.PerformanceMode);

        await mainVm.SetPerformanceModeCommand.ExecuteAsync("Balanced");
        Assert.True(mainVm.IsBalancedMode);
        Assert.False(settings.LowImpactPerformanceMode);
        Assert.False(settings.EnableTurboAutoScaling);

        mainVm.Dispose();
    }

    private sealed class AcPowerProvider : ISystemPowerStatusProvider
    {
        public event EventHandler? PowerModeChanged { add { } remove { } }
        public SystemPowerSnapshot GetPowerStatus() => new(true, false, 100, false);
        public void Dispose() { }
    }

    private sealed class NoOpQoS : IEcoQoSController
    {
        public bool IsSupported => true;
        public bool IsEcoModeEnabled { get; private set; }
        public bool SetEcoMode(bool enable)
        {
            IsEcoModeEnabled = enable;
            return true;
        }
    }

    private sealed class TrackingEngine : IDownloadEngine
    {
        private readonly IDownloadRepository _repo;
        public TrackingEngine(IDownloadRepository repo) => _repo = repo;
        public List<string> StartedIds { get; } = [];
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public event EventHandler<string>? TaskStateChanged;
        public bool IsIdleTimerRunning => false;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default) => Task.FromResult(new DownloadItem());
        public async Task StartAsync(string downloadId, CancellationToken ct = default)
        {
            StartedIds.Add(downloadId);
            var item = await _repo.GetByIdAsync(downloadId, ct);
            if (item is not null)
            {
                item.Status = DownloadStatus.Downloading;
                await _repo.UpsertAsync(item, ct);
            }
        }
        public async Task SimulateCompletedAsync(string downloadId)
        {
            var item = await _repo.GetByIdAsync(downloadId);
            if (item is not null)
            {
                item.Status = DownloadStatus.Completed;
                await _repo.UpsertAsync(item);
            }

            TaskStateChanged?.Invoke(this, downloadId);
        }
        public Task PauseAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpEngine : IDownloadEngine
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

    private sealed class NoOpDownloadRepo : IDownloadRepository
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

    private sealed class NoOpQueueRepo : IQueueRepository
    {
        public Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadQueue>>([]);
        public Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string queueId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class NoOpClipboard : IClipboardMonitorService
    {
        public bool IsMonitoring { get; private set; }
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected { add { } remove { } }
        public void Start() => IsMonitoring = true;
        public void Stop() => IsMonitoring = false;
        public void Dispose() { }
    }

    private sealed class NoOpNavigator : IWindowNavigator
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

    private sealed class NoOpNotifications : INotificationService
    {
        public void ShowDownloadCompleted(string filename, string finalPath) { }
        public void ShowDownloadFailed(string filename, string errorMessage) { }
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
