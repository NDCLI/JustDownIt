using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class DownloadRowViewModel : ObservableObject
{
    public DownloadRowViewModel(DownloadItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Id = item.Id;
        ApplyItem(item);
    }

    public string Id { get; }

    [ObservableProperty]
    private string _filename = string.Empty;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _finalPath = string.Empty;

    [ObservableProperty]
    private string _category = "General";

    [ObservableProperty]
    private string _queueId = "main";

    [ObservableProperty]
    private DownloadProtocol _protocol;

    [ObservableProperty]
    private DownloadStatus _status;

    [ObservableProperty]
    private long _totalBytes = -1;

    [ObservableProperty]
    private long _downloadedBytes;

    [ObservableProperty]
    private double _speedBytesPerSecond;

    [ObservableProperty]
    private TimeSpan? _estimatedRemaining;

    [ObservableProperty]
    private int _activeConnections;

    [ObservableProperty]
    private int _workStealCount;

    [ObservableProperty]
    private string? _errorMessage;

    public ObservableCollection<ChunkBarViewModel> Chunks { get; } = [];

    public double ProgressPercent =>
        TotalBytes > 0
            ? Math.Clamp((DownloadedBytes * 100.0) / TotalBytes, 0.0, 100.0)
            : (Status == DownloadStatus.Completed ? 100.0 : 0.0);

    public string SizeDisplay =>
        TotalBytes > 0
            ? $"{FormatBytes(DownloadedBytes)} / {FormatBytes(TotalBytes)}"
            : FormatBytes(DownloadedBytes);

    public string SpeedDisplay =>
        Status == DownloadStatus.Downloading && SpeedBytesPerSecond > 0
            ? FormatSpeed(SpeedBytesPerSecond)
            : "—";

    public string EtaDisplay =>
        Status == DownloadStatus.Downloading && EstimatedRemaining.HasValue
            ? FormatEta(EstimatedRemaining.Value)
            : "—";

    public string StatusDisplay => Status.ToString();

    public string ProgressDisplay => $"{ProgressPercent.ToString("0.0", CultureInfo.InvariantCulture)}%";

    public string SourceDisplay
    {
        get
        {
            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                return $"{uri.Host} · {Protocol} · {Category}";
            }

            return $"{Protocol} · {Category}";
        }
    }

    public string SaveDirectory
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FinalPath))
            {
                return "—";
            }

            var dir = System.IO.Path.GetDirectoryName(FinalPath);
            return string.IsNullOrWhiteSpace(dir) ? FinalPath : dir;
        }
    }

    public bool HasChunks => Chunks.Count > 0;

    public string ChunksSummary
    {
        get
        {
            if (Chunks.Count == 0)
            {
                return "0";
            }

            var completed = Chunks.Count(static c => c.State == ChunkState.Completed || c.ProgressRatio >= 0.999);
            return $"{completed} / {Chunks.Count}";
        }
    }

    public void ApplyPersistedChunks(IReadOnlyList<DownloadChunk> persistedChunks)
    {
        ArgumentNullException.ThrowIfNull(persistedChunks);
        Chunks.Clear();
        if (persistedChunks.Count > 0)
        {
            foreach (var chunk in persistedChunks.OrderBy(static c => c.ChunkIndex))
            {
                var bar = new ChunkBarViewModel();
                bar.UpdateFrom(chunk);
                Chunks.Add(bar);
            }
        }
        else if (Status == DownloadStatus.Completed && TotalBytes > 0)
        {
            var bar = new ChunkBarViewModel();
            bar.UpdateFrom(new DownloadChunk
            {
                ChunkIndex = 0,
                StartOffset = 0,
                EndOffset = Math.Max(0, TotalBytes - 1),
                CurrentOffset = TotalBytes,
                State = ChunkState.Completed
            });
            Chunks.Add(bar);
        }

        OnPropertyChanged(nameof(HasChunks));
        OnPropertyChanged(nameof(ChunksSummary));
    }

    public void ApplyItem(DownloadItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Filename = item.Filename;
        Url = item.Url;
        FinalPath = item.FinalPath;
        Category = item.Category;
        QueueId = item.QueueId;
        Protocol = item.Protocol;
        Status = item.Status;
        TotalBytes = item.TotalBytes;
        DownloadedBytes = item.DownloadedBytes;
        ErrorMessage = item.ErrorMessage;
        if (item.Status != DownloadStatus.Downloading)
        {
            SpeedBytesPerSecond = 0;
            EstimatedRemaining = null;
            ActiveConnections = 0;
        }

        NotifyComputedProperties();
    }

    public void ApplySnapshot(DownloadProgressSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var hadChunks = Chunks.Count > 0;
        var prevSummary = ChunksSummary;

        Filename = snapshot.Filename;
        Status = snapshot.Status;
        TotalBytes = snapshot.TotalBytes;
        DownloadedBytes = snapshot.DownloadedBytes;
        SpeedBytesPerSecond = snapshot.SpeedBytesPerSecond;
        EstimatedRemaining = snapshot.EstimatedRemaining;
        ActiveConnections = snapshot.ActiveConnections;
        WorkStealCount = snapshot.WorkStealCount;
        ErrorMessage = snapshot.ErrorMessage;

        while (Chunks.Count > snapshot.Chunks.Count)
        {
            Chunks.RemoveAt(Chunks.Count - 1);
        }

        for (var i = 0; i < snapshot.Chunks.Count; i++)
        {
            if (i < Chunks.Count)
            {
                Chunks[i].UpdateFrom(snapshot.Chunks[i]);
            }
            else
            {
                var bar = new ChunkBarViewModel();
                bar.UpdateFrom(snapshot.Chunks[i]);
                Chunks.Add(bar);
            }
        }

        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressDisplay));
        OnPropertyChanged(nameof(SizeDisplay));
        OnPropertyChanged(nameof(SpeedDisplay));
        OnPropertyChanged(nameof(EtaDisplay));
        OnPropertyChanged(nameof(StatusDisplay));

        if (hadChunks != (Chunks.Count > 0))
        {
            OnPropertyChanged(nameof(HasChunks));
        }

        if (!string.Equals(prevSummary, ChunksSummary, StringComparison.Ordinal))
        {
            OnPropertyChanged(nameof(ChunksSummary));
        }
    }

    public void ApplyTorrentSnapshot(TorrentProgressSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        Filename = snapshot.Name;
        Status = snapshot.Status;
        TotalBytes = snapshot.TotalBytes;
        DownloadedBytes = snapshot.DownloadedBytes;
        SpeedBytesPerSecond = snapshot.DownloadRateBps;
        ActiveConnections = snapshot.Seeders + snapshot.Peers;
        EstimatedRemaining = snapshot.DownloadRateBps > 0 && snapshot.TotalBytes > snapshot.DownloadedBytes
            ? TimeSpan.FromSeconds((snapshot.TotalBytes - snapshot.DownloadedBytes) / snapshot.DownloadRateBps)
            : null;

        NotifyComputedProperties();
    }

    private void NotifyComputedProperties()
    {
        OnPropertyChanged(nameof(ProgressPercent));
        OnPropertyChanged(nameof(ProgressDisplay));
        OnPropertyChanged(nameof(SizeDisplay));
        OnPropertyChanged(nameof(SpeedDisplay));
        OnPropertyChanged(nameof(EtaDisplay));
        OnPropertyChanged(nameof(StatusDisplay));
        OnPropertyChanged(nameof(SourceDisplay));
        OnPropertyChanged(nameof(SaveDirectory));
        OnPropertyChanged(nameof(HasChunks));
        OnPropertyChanged(nameof(ChunksSummary));
    }

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "Unknown";
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }

        return unit == 0
            ? $"{bytes.ToString(CultureInfo.InvariantCulture)} B"
            : $"{value.ToString("0.00", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return "0 B/s";
        }

        string[] units = ["B/s", "KB/s", "MB/s", "GB/s"];
        var value = bytesPerSecond;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }

        return $"{value.ToString("0.0", CultureInfo.InvariantCulture)} {units[unit]}";
    }

    public static string FormatEta(TimeSpan eta)
    {
        if (eta.TotalHours >= 1)
        {
            return eta.ToString(@"hh\:mm\:ss", CultureInfo.InvariantCulture);
        }

        return eta.ToString(@"mm\:ss", CultureInfo.InvariantCulture);
    }
}
