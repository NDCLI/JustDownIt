using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using JustDownIt.Core.Models;
using JustDownIt.Core.Text;
using Wpf.Ui.Controls;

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
    private bool _isChecked;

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

    public string? ThumbnailUrl => TryExtractYouTubeThumbnailUrl(Url);

    public bool HasThumbnail => !string.IsNullOrWhiteSpace(ThumbnailUrl);

    public SymbolRegular FileTypeSymbol
    {
        get
        {
            if (Protocol == DownloadProtocol.Torrent) return SymbolRegular.Globe24;
            if (Protocol == DownloadProtocol.Media) return SymbolRegular.Video24;

            return Category?.ToLowerInvariant() switch
            {
                "video" => SymbolRegular.Video24,
                "audio" => SymbolRegular.MusicNote224,
                "archives" => SymbolRegular.FolderZip24,
                "documents" => SymbolRegular.Document24,
                "programs" => SymbolRegular.Apps24,
                _ => GuessSymbolFromExtension(Filename)
            };
        }
    }

    public string FileTypeBadgeText
    {
        get
        {
            if (Protocol == DownloadProtocol.Torrent) return "TOR";
            if (!string.IsNullOrWhiteSpace(ThumbnailUrl)) return "YT";

            var ext = System.IO.Path.GetExtension(Filename)?.TrimStart('.').ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(ext) && ext.Length <= 4)
            {
                return ext;
            }

            if (Protocol == DownloadProtocol.Media) return "VID";
            return Category?.ToLowerInvariant() switch
            {
                "video" => "VID",
                "audio" => "AUD",
                "archives" => "ZIP",
                "documents" => "DOC",
                "programs" => "APP",
                _ => "FILE"
            };
        }
    }

    public string FileTypeBadgeColorHex
    {
        get
        {
            if (Protocol == DownloadProtocol.Torrent) return "#14B8A6";
            if (Protocol == DownloadProtocol.Media || string.Equals(Category, "Video", StringComparison.OrdinalIgnoreCase)) return "#EF4444";
            if (string.Equals(Category, "Audio", StringComparison.OrdinalIgnoreCase)) return "#A855F7";
            if (string.Equals(Category, "Archives", StringComparison.OrdinalIgnoreCase)) return "#F59E0B";
            if (string.Equals(Category, "Documents", StringComparison.OrdinalIgnoreCase)) return "#3B82F6";
            if (string.Equals(Category, "Programs", StringComparison.OrdinalIgnoreCase)) return "#10B981";
            return "#64748B";
        }
    }

    private static SymbolRegular GuessSymbolFromExtension(string filename)
    {
        var ext = System.IO.Path.GetExtension(filename)?.ToLowerInvariant();
        return ext switch
        {
            ".mp4" or ".mkv" or ".webm" or ".avi" or ".mov" => SymbolRegular.Video24,
            ".mp3" or ".flac" or ".wav" or ".m4a" or ".ogg" => SymbolRegular.MusicNote224,
            ".zip" or ".rar" or ".7z" or ".tar" or ".gz" or ".iso" => SymbolRegular.FolderZip24,
            ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".txt" or ".md" => SymbolRegular.Document24,
            ".exe" or ".msi" or ".msix" => SymbolRegular.Apps24,
            ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" => SymbolRegular.Image24,
            _ => SymbolRegular.ArrowDownload24
        };
    }

    private static readonly Regex YouTubeShortOrEmbedRegex = new(
        @"/(?:shorts|embed|live)/([A-Za-z0-9_-]{6,})",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? TryExtractYouTubeThumbnailUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var host = uri.Host.ToLowerInvariant();
        string? videoId = null;
        if (host.Contains("youtube.com", StringComparison.Ordinal))
        {
            var query = uri.Query.TrimStart('?');
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                if (pair.StartsWith("v=", StringComparison.OrdinalIgnoreCase))
                {
                    videoId = Uri.UnescapeDataString(pair[2..]).Trim();
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(videoId))
            {
                var match = YouTubeShortOrEmbedRegex.Match(uri.AbsolutePath);
                if (match.Success)
                {
                    videoId = match.Groups[1].Value;
                }
            }
        }
        else if (host == "youtu.be")
        {
            var seg = uri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(seg))
            {
                videoId = seg;
            }
        }

        return !string.IsNullOrWhiteSpace(videoId) && videoId.Length >= 6
            ? $"https://i.ytimg.com/vi/{videoId}/mqdefault.jpg"
            : null;
    }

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
        Filename = FilenameEncodingHelper.NormalizeFilename(item.Filename);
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

        Filename = FilenameEncodingHelper.NormalizeFilename(snapshot.Filename);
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
        OnPropertyChanged(nameof(ThumbnailUrl));
        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(FileTypeSymbol));
        OnPropertyChanged(nameof(FileTypeBadgeText));
        OnPropertyChanged(nameof(FileTypeBadgeColorHex));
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
