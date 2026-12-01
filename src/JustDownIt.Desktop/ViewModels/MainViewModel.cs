using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Shell;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int MaxGraphSamples = 40;

    private readonly IDownloadEngine _engine;
    private readonly IDownloadRepository _downloadRepository;
    private readonly IQueueRepository _queueRepository;
    private readonly IEcoPowerService _ecoPowerService;
    private readonly IClipboardMonitorService _clipboardMonitor;
    private readonly PortableSettings _settings;
    private readonly IWindowNavigator _navigator;
    private readonly INotificationService _notifications;
    private readonly MiniWidgetViewModel _miniWidgetViewModel;
    private readonly Action<Action> _uiDispatcher;
    private readonly ITorrentEngine? _torrentEngine;
    private readonly UiThrottleDispatcher<EngineSnapshot> _snapshotThrottler;
    private readonly List<double> _rawSpeedSamples = [];
    private int _disposed;

    [ObservableProperty]
    private DownloadRowViewModel? _selectedDownload;

    [ObservableProperty]
    private string _selectedStatusFilter = "All";

    [ObservableProperty]
    private string _selectedCategoryFilter = "All";

    [ObservableProperty]
    private string _selectedQueueFilter = "All";

    [ObservableProperty]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private bool _isInspectorExpanded = true;

    [ObservableProperty]
    private TaskbarItemProgressState _taskbarProgressState = TaskbarItemProgressState.None;

    [ObservableProperty]
    private double _taskbarProgressValue;

    [ObservableProperty]
    private string _aggregateSpeedDisplay = "0 B/s";

    [ObservableProperty]
    private string _powerProfileBadge = "AC Power";

    [ObservableProperty]
    private bool _isMiniWidgetVisible;

    [ObservableProperty]
    private bool _isDropZoneVisible;

    [ObservableProperty]
    private PointCollection _speedGraphPoints = [];

    public MainViewModel(
        IDownloadEngine engine,
        IDownloadRepository downloadRepository,
        IQueueRepository queueRepository,
        IEcoPowerService ecoPowerService,
        IClipboardMonitorService clipboardMonitor,
        PortableSettings settings,
        IWindowNavigator navigator,
        INotificationService notifications,
        MiniWidgetViewModel miniWidgetViewModel,
        Action<Action>? uiDispatcher = null,
        ITorrentEngine? torrentEngine = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _downloadRepository = downloadRepository ?? throw new ArgumentNullException(nameof(downloadRepository));
        _queueRepository = queueRepository ?? throw new ArgumentNullException(nameof(queueRepository));
        _ecoPowerService = ecoPowerService ?? throw new ArgumentNullException(nameof(ecoPowerService));
        _clipboardMonitor = clipboardMonitor ?? throw new ArgumentNullException(nameof(clipboardMonitor));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _notifications = notifications ?? throw new ArgumentNullException(nameof(notifications));
        _miniWidgetViewModel = miniWidgetViewModel ?? throw new ArgumentNullException(nameof(miniWidgetViewModel));
        _uiDispatcher = uiDispatcher ?? DefaultWpfDispatch;
        _torrentEngine = torrentEngine;

        _snapshotThrottler = new UiThrottleDispatcher<EngineSnapshot>(
            () => _ecoPowerService.CurrentPolicy.UiRefreshIntervalMs,
            snap => _uiDispatcher(() => ApplySnapshotOnUi(snap)));

        _isMiniWidgetVisible = _settings.EnableMiniWidget;
        _isDropZoneVisible = _settings.EnableDropZone;
        UpdatePowerBadge(_ecoPowerService.CurrentPolicy);

        _engine.SnapshotUpdated += OnEngineSnapshotUpdated;
        _ecoPowerService.PolicyChanged += OnEcoPolicyChanged;
        _clipboardMonitor.UrlsDetected += OnClipboardUrlsDetected;
        if (_torrentEngine is not null)
        {
            _torrentEngine.TorrentProgressUpdated += OnTorrentProgressUpdated;
        }
    }

    public ObservableCollection<DownloadRowViewModel> AllDownloads { get; } = [];
    public ObservableCollection<DownloadRowViewModel> FilteredDownloads { get; } = [];
    public ObservableCollection<DownloadQueue> Queues { get; } = [];
    public ObservableCollection<DownloadLogEntry> SelectedItemLogs { get; } = [];

    public IReadOnlyList<string> StatusFilters { get; } =
        ["All", "Downloading", "Paused", "Completed", "Failed", "Queued"];

    public IReadOnlyList<string> CategoryFilters { get; } =
        ["All", "General", "Video", "Audio", "Documents", "Archives", "Programs", "Torrents"];

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var items = await _downloadRepository.GetAllAsync(ct).ConfigureAwait(false);
        var queues = await _queueRepository.GetAllAsync(ct).ConfigureAwait(false);

        _uiDispatcher(() =>
        {
            AllDownloads.Clear();
            foreach (var item in items)
            {
                AllDownloads.Add(new DownloadRowViewModel(item));
            }

            Queues.Clear();
            Queues.Add(new DownloadQueue { Id = "All", Name = "All Queues" });
            foreach (var q in queues)
            {
                Queues.Add(q);
            }

            ApplyFilters();
        });
    }

    partial void OnSelectedStatusFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedCategoryFilterChanged(string value) => ApplyFilters();
    partial void OnSelectedQueueFilterChanged(string value) => ApplyFilters();
    partial void OnSearchQueryChanged(string value) => ApplyFilters();

    partial void OnSelectedDownloadChanged(DownloadRowViewModel? value)
    {
        if (value is null)
        {
            SelectedItemLogs.Clear();
            return;
        }

        _ = RefreshSelectedLogsAsync(value.Id);
    }

    public void ApplyFilters()
    {
        FilteredDownloads.Clear();
        foreach (var row in AllDownloads)
        {
            if (!MatchesFilters(row))
            {
                continue;
            }

            FilteredDownloads.Add(row);
        }
    }

    public void HandleWindowHiddenToTray()
    {
        _ecoPowerService.SetBackgroundMode(true);
        _rawSpeedSamples.Clear();
        SpeedGraphPoints = [];
        SelectedItemLogs.Clear();
    }

    public void HandleWindowRestored()
    {
        _ecoPowerService.SetBackgroundMode(false);
        if (SelectedDownload is not null)
        {
            _ = RefreshSelectedLogsAsync(SelectedDownload.Id);
        }
    }

    internal void ApplySnapshotOnUi(EngineSnapshot snapshot)
    {
        AggregateSpeedDisplay = snapshot.AggregateSpeedBytesPerSecond > 0
            ? DownloadRowViewModel.FormatSpeed(snapshot.AggregateSpeedBytesPerSecond)
            : "0 B/s";

        _miniWidgetViewModel.UpdateFromSnapshot(snapshot, _ecoPowerService.CurrentProfile);

        var activeIds = new HashSet<string>(StringComparer.Ordinal);
        long totalBytes = 0;
        long downloadedBytes = 0;

        foreach (var snap in snapshot.Items)
        {
            activeIds.Add(snap.DownloadId);
            if (snap.TotalBytes > 0)
            {
                totalBytes += snap.TotalBytes;
                downloadedBytes += Math.Min(snap.DownloadedBytes, snap.TotalBytes);
            }

            var row = AllDownloads.FirstOrDefault(r => string.Equals(r.Id, snap.DownloadId, StringComparison.Ordinal));
            if (row is not null)
            {
                row.ApplySnapshot(snap);
            }
        }

        if (snapshot.ActiveDownloadCount > 0)
        {
            if (totalBytes > 0)
            {
                TaskbarProgressState = TaskbarItemProgressState.Normal;
                TaskbarProgressValue = Math.Clamp((double)downloadedBytes / totalBytes, 0.0, 1.0);
            }
            else
            {
                TaskbarProgressState = TaskbarItemProgressState.Indeterminate;
                TaskbarProgressValue = 0;
            }
        }
        else
        {
            TaskbarProgressState = TaskbarItemProgressState.None;
            TaskbarProgressValue = 0;
            _ = SyncNonActiveRowsFromRepositoryAsync(activeIds);
        }

        if (!_ecoPowerService.IsBackgroundMode && IsInspectorExpanded)
        {
            UpdateSpeedGraph(snapshot.AggregateSpeedBytesPerSecond);
        }
    }

    private async Task SyncNonActiveRowsFromRepositoryAsync(HashSet<string> activeIds)
    {
        try
        {
            var all = await _downloadRepository.GetAllAsync().ConfigureAwait(false);
            _uiDispatcher(() =>
            {
                var changed = false;
                foreach (var item in all)
                {
                    if (activeIds.Contains(item.Id))
                    {
                        continue;
                    }

                    var row = AllDownloads.FirstOrDefault(r => string.Equals(r.Id, item.Id, StringComparison.Ordinal));
                    if (row is null)
                    {
                        AllDownloads.Insert(0, new DownloadRowViewModel(item));
                        changed = true;
                        continue;
                    }

                    var previousStatus = row.Status;
                    row.ApplyItem(item);
                    if (previousStatus != item.Status)
                    {
                        changed = true;
                        if (item.Status == DownloadStatus.Completed)
                        {
                            _notifications.ShowDownloadCompleted(item.Filename, item.FinalPath);
                        }
                        else if (item.Status == DownloadStatus.Failed)
                        {
                            _notifications.ShowDownloadFailed(item.Filename, item.ErrorMessage ?? "Download failed.");
                        }
                    }
                }

                if (changed)
                {
                    ApplyFilters();
                }
            });
        }
        catch
        {
            // Ignore transient shutdown repository reads.
        }
    }

    private async Task RefreshSelectedLogsAsync(string downloadId)
    {
        try
        {
            var logs = await _downloadRepository.GetLogsAsync(downloadId, 100).ConfigureAwait(false);
            _uiDispatcher(() =>
            {
                SelectedItemLogs.Clear();
                foreach (var entry in logs)
                {
                    SelectedItemLogs.Add(entry);
                }
            });
        }
        catch
        {
            // Ignore transient repository errors.
        }
    }

    private void UpdateSpeedGraph(double speedBytesPerSecond)
    {
        _rawSpeedSamples.Add(speedBytesPerSecond);
        if (_rawSpeedSamples.Count > MaxGraphSamples)
        {
            _rawSpeedSamples.RemoveAt(0);
        }

        var maxSpeed = Math.Max(1024.0, _rawSpeedSamples.Max());
        const double width = 320.0;
        const double height = 72.0;

        var points = new PointCollection(_rawSpeedSamples.Count);
        var stepX = _rawSpeedSamples.Count > 1 ? width / (_rawSpeedSamples.Count - 1) : width;

        for (var i = 0; i < _rawSpeedSamples.Count; i++)
        {
            var x = i * stepX;
            var y = height - Math.Clamp((_rawSpeedSamples[i] / maxSpeed) * (height - 6.0), 0.0, height - 6.0) - 3.0;
            points.Add(new Point(x, y));
        }

        SpeedGraphPoints = points;
    }

    private bool MatchesFilters(DownloadRowViewModel row)
    {
        if (!string.Equals(SelectedStatusFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.Equals(row.Status.ToString(), SelectedStatusFilter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!string.Equals(SelectedCategoryFilter, "All", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(SelectedCategoryFilter, "Torrents", StringComparison.OrdinalIgnoreCase))
            {
                if (row.Protocol != DownloadProtocol.Torrent)
                {
                    return false;
                }
            }
            else if (!string.Equals(row.Category, SelectedCategoryFilter, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (!string.Equals(SelectedQueueFilter, "All", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(row.QueueId, SelectedQueueFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.Trim();
            if (!row.Filename.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !row.Url.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void OnEngineSnapshotUpdated(object? sender, EngineSnapshot snapshot)
    {
        _snapshotThrottler.TrySubmit(snapshot);
    }

    private void OnTorrentProgressUpdated(object? sender, TorrentProgressSnapshot snapshot)
    {
        _uiDispatcher(() =>
        {
            var row = AllDownloads.FirstOrDefault(r => string.Equals(r.Id, snapshot.DownloadId, StringComparison.Ordinal));
            if (row is not null)
            {
                row.ApplyTorrentSnapshot(snapshot);
            }
        });
    }

    private void OnEcoPolicyChanged(object? sender, EcoPolicy policy)
    {
        _uiDispatcher(() => UpdatePowerBadge(policy));
    }

    private void OnClipboardUrlsDetected(object? sender, ClipboardUrlDetectedEventArgs e)
    {
        if (!_settings.EnableClipboardMonitor || e.Urls.Count == 0)
        {
            return;
        }

        _uiDispatcher(() => _navigator.ShowAddDownloadDialog(e.Urls[0]));
    }

    private void UpdatePowerBadge(EcoPolicy policy)
    {
        PowerProfileBadge = policy.Profile switch
        {
            PowerProfile.BatterySaver => "Battery Saver (Eco)",
            PowerProfile.Battery => "On Battery (Eco)",
            _ => "AC Power"
        };
    }

    [RelayCommand]
    private void AddUrl()
    {
        _navigator.ShowAddDownloadDialog();
        _ = LoadAsync();
    }

    [RelayCommand]
    private async Task StartSelectedAsync()
    {
        if (SelectedDownload is null)
        {
            return;
        }

        if (SelectedDownload.Protocol == DownloadProtocol.Torrent && _torrentEngine is not null)
        {
            await _torrentEngine.ResumeTorrentAsync(SelectedDownload.Id).ConfigureAwait(false);
        }
        else
        {
            await _engine.ResumeAsync(SelectedDownload.Id).ConfigureAwait(false);
        }

        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task PauseSelectedAsync()
    {
        if (SelectedDownload is null)
        {
            return;
        }

        if (SelectedDownload.Protocol == DownloadProtocol.Torrent && _torrentEngine is not null)
        {
            await _torrentEngine.PauseTorrentAsync(SelectedDownload.Id).ConfigureAwait(false);
        }
        else
        {
            await _engine.PauseAsync(SelectedDownload.Id).ConfigureAwait(false);
        }

        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task StopAllAsync()
    {
        foreach (var snap in _engine.GetActiveSnapshots())
        {
            await _engine.PauseAsync(snap.DownloadId).ConfigureAwait(false);
        }

        if (_torrentEngine is not null)
        {
            foreach (var torrent in _torrentEngine.GetActiveTorrents())
            {
                await _torrentEngine.PauseTorrentAsync(torrent.DownloadId).ConfigureAwait(false);
            }
        }

        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenSelectedFile()
    {
        if (SelectedDownload is not null)
        {
            _navigator.OpenFile(SelectedDownload.FinalPath);
        }
    }

    [RelayCommand]
    private void OpenSelectedFolder()
    {
        if (SelectedDownload is not null)
        {
            _navigator.OpenContainingFolder(SelectedDownload.FinalPath);
        }
    }

    [RelayCommand]
    private void OpenTaskDetails()
    {
        if (SelectedDownload is not null)
        {
            _navigator.ShowTaskDetailsWindow(SelectedDownload.Id);
        }
    }

    [RelayCommand]
    private async Task RemoveSelectedAsync()
    {
        if (SelectedDownload is null)
        {
            return;
        }

        var id = SelectedDownload.Id;
        if (SelectedDownload.Protocol == DownloadProtocol.Torrent && _torrentEngine is not null)
        {
            await _torrentEngine.StopAndRemoveTorrentAsync(id, deleteFiles: false).ConfigureAwait(false);
        }
        else
        {
            await _engine.CancelAsync(id, deleteFiles: false).ConfigureAwait(false);
        }

        await _downloadRepository.DeleteAsync(id).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task DeleteSelectedWithFileAsync()
    {
        if (SelectedDownload is null)
        {
            return;
        }

        var id = SelectedDownload.Id;
        if (SelectedDownload.Protocol == DownloadProtocol.Torrent && _torrentEngine is not null)
        {
            await _torrentEngine.StopAndRemoveTorrentAsync(id, deleteFiles: true).ConfigureAwait(false);
        }
        else
        {
            await _engine.CancelAsync(id, deleteFiles: true).ConfigureAwait(false);
        }

        await _downloadRepository.DeleteAsync(id).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private void OpenSettings()
    {
        _navigator.ShowSettingsWindow();
    }

    [RelayCommand]
    private void OpenMediaDownload()
    {
        _navigator.ShowMediaDownloadDialog();
        _ = LoadAsync();
    }

    [RelayCommand]
    private void OpenTorrentDialog()
    {
        _navigator.ShowTorrentSelectionDialog();
        _ = LoadAsync();
    }

    [RelayCommand]
    private void OpenBatchDownload()
    {
        _navigator.ShowBatchDownloadDialog();
        _ = LoadAsync();
    }

    [RelayCommand]
    private void OpenQueueManager()
    {
        _navigator.ShowQueueManagerWindow();
        _ = LoadAsync();
    }

    [RelayCommand]
    private void OpenCategoryRules()
    {
        _navigator.ShowCategoryRulesWindow();
    }

    [RelayCommand]
    private void ToggleMiniWidget()
    {
        IsMiniWidgetVisible = !IsMiniWidgetVisible;
        _settings.EnableMiniWidget = IsMiniWidgetVisible;
        _navigator.SetMiniWidgetVisible(IsMiniWidgetVisible);
    }

    [RelayCommand]
    private void ToggleDropZone()
    {
        IsDropZoneVisible = !IsDropZoneVisible;
        _settings.EnableDropZone = IsDropZoneVisible;
        _navigator.SetDropZoneVisible(IsDropZoneVisible);
    }

    [RelayCommand]
    private void ToggleInspector()
    {
        IsInspectorExpanded = !IsInspectorExpanded;
    }

    private static void DefaultWpfDispatch(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return;
        }

        if (!dispatcher.HasShutdownStarted)
        {
            _ = dispatcher.InvokeAsync(action);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _engine.SnapshotUpdated -= OnEngineSnapshotUpdated;
        _ecoPowerService.PolicyChanged -= OnEcoPolicyChanged;
        _clipboardMonitor.UrlsDetected -= OnClipboardUrlsDetected;
        if (_torrentEngine is not null)
        {
            _torrentEngine.TorrentProgressUpdated -= OnTorrentProgressUpdated;
        }

        _snapshotThrottler.Dispose();
    }
}
