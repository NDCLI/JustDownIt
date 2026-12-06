using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class TorrentFileOptionViewModel : ObservableObject
{
    private readonly Action _onSelectionChanged;
    private bool _syncing;

    public TorrentFileOptionViewModel(TorrentFileEntry entry, Action? onSelectionChanged = null)
    {
        Index = entry.Index;
        RelativePath = entry.RelativePath;
        LengthBytes = entry.LengthBytes;
        ProgressPercent = entry.ProgressPercent;
        _onSelectionChanged = onSelectionChanged ?? (() => { });
        _priority = entry.Selected
            ? (entry.Priority == TorrentFilePriority.DoNotDownload ? TorrentFilePriority.Normal : entry.Priority)
            : TorrentFilePriority.DoNotDownload;
        _isSelected = entry.Selected && _priority != TorrentFilePriority.DoNotDownload;
    }

    public int Index { get; }
    public string RelativePath { get; }
    public long LengthBytes { get; }
    public double ProgressPercent { get; }
    public string SizeDisplay => DownloadRowViewModel.FormatBytes(LengthBytes);
    public string ProgressDisplay => $"{ProgressPercent:0.0}%";
    public string ExtensionDisplay => Path.GetExtension(RelativePath).TrimStart('.').ToUpperInvariant();

    public static IReadOnlyList<TorrentFilePriority> AvailablePriorities { get; } =
    [
        TorrentFilePriority.High,
        TorrentFilePriority.Normal,
        TorrentFilePriority.Low,
        TorrentFilePriority.DoNotDownload
    ];

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private TorrentFilePriority _priority;

    partial void OnIsSelectedChanged(bool value)
    {
        if (_syncing)
        {
            return;
        }

        _syncing = true;
        try
        {
            if (!value)
            {
                Priority = TorrentFilePriority.DoNotDownload;
            }
            else if (Priority == TorrentFilePriority.DoNotDownload)
            {
                Priority = TorrentFilePriority.Normal;
            }
        }
        finally
        {
            _syncing = false;
        }

        _onSelectionChanged();
    }

    partial void OnPriorityChanged(TorrentFilePriority value)
    {
        if (_syncing)
        {
            return;
        }

        _syncing = true;
        try
        {
            IsSelected = value != TorrentFilePriority.DoNotDownload;
        }
        finally
        {
            _syncing = false;
        }

        _onSelectionChanged();
    }
}

public sealed partial class TorrentSelectionViewModel : ObservableObject, IDisposable
{
    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v", ".ts", ".flv", ".mpg", ".mpeg"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".flac", ".wav", ".m4a", ".aac", ".ogg", ".opus", ".wma", ".alac"
    };

    private static readonly HashSet<string> SubtitleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".srt", ".ass", ".ssa", ".vtt", ".sub", ".idx"
    };

    private readonly ITorrentEngine _torrentEngine;
    private readonly PortableSettings _settings;
    private readonly List<TorrentFileOptionViewModel> _allFiles = [];
    private CancellationTokenSource? _inspectCts;

    [ObservableProperty]
    private string _sourceInput = string.Empty;

    [ObservableProperty]
    private string _saveDirectory = string.Empty;

    [ObservableProperty]
    private string _torrentName = string.Empty;

    [ObservableProperty]
    private string _infoHash = string.Empty;

    [ObservableProperty]
    private long _uploadLimitKbps;

    [ObservableProperty]
    private double _shareRatioLimit = 1.0;

    [ObservableProperty]
    private bool _sequentialDownload;

    [ObservableProperty]
    private string _fileSearchQuery = string.Empty;

    [ObservableProperty]
    private string _selectionSummary = string.Empty;

    [ObservableProperty]
    private bool _isFetchingMetadata;

    [ObservableProperty]
    private bool _isEditingExistingTorrent;

    [ObservableProperty]
    private string? _editingDownloadId;

    [ObservableProperty]
    private string? _statusMessage;

    public TorrentSelectionViewModel(ITorrentEngine torrentEngine, PortableSettings settings)
    {
        _torrentEngine = torrentEngine ?? throw new ArgumentNullException(nameof(torrentEngine));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _saveDirectory = _settings.DefaultDownloadDirectory;
    }

    public ObservableCollection<TorrentFileOptionViewModel> Files { get; } = [];

    public bool IsNewTorrentMode => !IsEditingExistingTorrent;

    public event EventHandler<bool>? CloseRequested;

    partial void OnIsEditingExistingTorrentChanged(bool value) => OnPropertyChanged(nameof(IsNewTorrentMode));

    partial void OnFileSearchQueryChanged(string value) => ApplyFileFilter();

    public async Task LoadExistingTorrentFilesAsync(string downloadId, string torrentDisplayName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        IsEditingExistingTorrent = true;
        EditingDownloadId = downloadId;
        TorrentName = torrentDisplayName;
        StatusMessage = "Loading torrent files...";

        try
        {
            var entries = await _torrentEngine.GetTorrentFilesAsync(downloadId);
            PopulateFiles(entries);
            StatusMessage = entries.Count > 0
                ? $"Loaded {entries.Count} file(s). Toggle checkboxes or priorities, then click Apply."
                : "No file list available yet (wait for Magnet metadata to finish fetching).";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private async Task InspectAsync()
    {
        if (string.IsNullOrWhiteSpace(SourceInput))
        {
            StatusMessage = "Enter a .torrent path or magnet:? link.";
            return;
        }

        CancelOngoingInspect();
        var src = SourceInput.Trim();
        var isMagnet = src.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase);

        try
        {
            if (isMagnet)
            {
                // First parse instant info hash + name
                var quick = await _torrentEngine.InspectAsync(src);
                TorrentName = quick.Name;
                InfoHash = quick.InfoHash;
                StatusMessage = $"Magnet ({quick.InfoHash[..Math.Min(8, quick.InfoHash.Length)]}...) — fetching file list from DHT/peers...";

                IsFetchingMetadata = true;
                _inspectCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var progress = new Progress<string>(msg => StatusMessage = msg);
                var full = await _torrentEngine.InspectMagnetMetadataAsync(src, progress, _inspectCts.Token);
                TorrentName = full.Name;
                InfoHash = full.InfoHash;
                PopulateFiles(full.Files);
                StatusMessage = $"{full.Files.Count} file(s) · {DownloadRowViewModel.FormatBytes(full.TotalBytes)}";
            }
            else
            {
                var meta = await _torrentEngine.InspectAsync(src);
                TorrentName = meta.Name;
                InfoHash = meta.InfoHash;
                PopulateFiles(meta.Files);
                StatusMessage = $"{meta.Files.Count} file(s) · {DownloadRowViewModel.FormatBytes(meta.TotalBytes)}";
            }
        }
        catch (OperationCanceledException)
        {
            StatusMessage = "Magnet metadata lookup canceled. You can still start downloading directly.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsFetchingMetadata = false;
        }
    }

    [RelayCommand]
    private void CancelMagnetFetch()
    {
        CancelOngoingInspect();
        IsFetchingMetadata = false;
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var f in Files)
        {
            f.IsSelected = true;
        }

        UpdateSelectionSummary();
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var f in Files)
        {
            f.IsSelected = false;
        }

        UpdateSelectionSummary();
    }

    [RelayCommand]
    private void InvertSelection()
    {
        foreach (var f in Files)
        {
            f.IsSelected = !f.IsSelected;
        }

        UpdateSelectionSummary();
    }

    [RelayCommand]
    private void SelectVideoOnly() => SelectByExtensionSet(VideoExtensions);

    [RelayCommand]
    private void SelectAudioOnly() => SelectByExtensionSet(AudioExtensions);

    [RelayCommand]
    private void SelectSubtitlesOnly() => SelectByExtensionSet(SubtitleExtensions);

    [RelayCommand]
    private async Task StartAsync()
    {
        if (IsEditingExistingTorrent && !string.IsNullOrWhiteSpace(EditingDownloadId))
        {
            try
            {
                var priorities = _allFiles.ToDictionary(static f => f.Index, static f => f.Priority);
                await _torrentEngine.UpdateTorrentFileSelectionAsync(EditingDownloadId, priorities).ConfigureAwait(false);
                CloseRequested?.Invoke(this, true);
            }
            catch (Exception ex)
            {
                StatusMessage = ex.Message;
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(SourceInput))
        {
            StatusMessage = "Specify a .torrent file or magnet link.";
            return;
        }

        CancelOngoingInspect();

        try
        {
            IReadOnlyList<int>? selectedIndices = _allFiles.Count > 0
                ? _allFiles.Where(static f => f.IsSelected).Select(static f => f.Index).ToList()
                : null;
            IReadOnlyDictionary<int, TorrentFilePriority>? filePriorities = _allFiles.Count > 0
                ? _allFiles.ToDictionary(static f => f.Index, static f => f.Priority)
                : null;

            await _torrentEngine.StartTorrentAsync(new TorrentStartRequest(
                SourcePathOrMagnet: SourceInput.Trim(),
                SaveDirectory: string.IsNullOrWhiteSpace(SaveDirectory) ? _settings.DefaultDownloadDirectory : SaveDirectory.Trim(),
                SelectedFileIndices: selectedIndices,
                UploadLimitBytesPerSecond: Math.Max(0, UploadLimitKbps) * 1024L,
                ShareRatioLimit: ShareRatioLimit > 0 ? ShareRatioLimit : null,
                FilePriorities: filePriorities,
                SequentialDownload: SequentialDownload)).ConfigureAwait(false);

            CloseRequested?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        CancelOngoingInspect();
        CloseRequested?.Invoke(this, false);
    }

    private void PopulateFiles(IReadOnlyList<TorrentFileEntry> entries)
    {
        _allFiles.Clear();
        foreach (var e in entries)
        {
            _allFiles.Add(new TorrentFileOptionViewModel(e, UpdateSelectionSummary));
        }

        ApplyFileFilter();
        UpdateSelectionSummary();
    }

    private void ApplyFileFilter()
    {
        Files.Clear();
        var q = FileSearchQuery?.Trim() ?? string.Empty;
        foreach (var item in _allFiles)
        {
            if (string.IsNullOrEmpty(q) ||
                item.RelativePath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                item.ExtensionDisplay.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                Files.Add(item);
            }
        }
    }

    private void SelectByExtensionSet(HashSet<string> extensions)
    {
        foreach (var f in _allFiles)
        {
            var ext = Path.GetExtension(f.RelativePath);
            f.IsSelected = !string.IsNullOrEmpty(ext) && extensions.Contains(ext);
        }

        UpdateSelectionSummary();
    }

    private void UpdateSelectionSummary()
    {
        if (_allFiles.Count == 0)
        {
            SelectionSummary = string.Empty;
            return;
        }

        var selectedCount = 0;
        long selectedBytes = 0;
        long totalBytes = 0;
        foreach (var f in _allFiles)
        {
            totalBytes += f.LengthBytes;
            if (f.IsSelected)
            {
                selectedCount++;
                selectedBytes += f.LengthBytes;
            }
        }

        SelectionSummary = $"{selectedCount} / {_allFiles.Count} · {DownloadRowViewModel.FormatBytes(selectedBytes)} / {DownloadRowViewModel.FormatBytes(totalBytes)}";
    }

    private void CancelOngoingInspect()
    {
        var cts = Interlocked.Exchange(ref _inspectCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Ignore.
            }
            finally
            {
                cts.Dispose();
            }
        }
    }

    public void Dispose() => CancelOngoingInspect();
}
