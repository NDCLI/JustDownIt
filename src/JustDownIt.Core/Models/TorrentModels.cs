namespace JustDownIt.Core.Models;

public enum TorrentFilePriority
{
    DoNotDownload = 0,
    Low = 1,
    Normal = 2,
    High = 3
}

public sealed record TorrentFileEntry(
    int Index,
    string RelativePath,
    long LengthBytes,
    bool Selected = true,
    TorrentFilePriority Priority = TorrentFilePriority.Normal,
    double ProgressPercent = 0.0);

public sealed record TorrentMetadata(
    string Source,
    bool IsMagnet,
    string Name,
    string InfoHash,
    long TotalBytes,
    IReadOnlyList<TorrentFileEntry> Files);

public sealed record TorrentStartRequest(
    string SourcePathOrMagnet,
    string SaveDirectory,
    IReadOnlyList<int>? SelectedFileIndices = null,
    long UploadLimitBytesPerSecond = 0,
    double? ShareRatioLimit = 1.0,
    string QueueId = "main",
    IReadOnlyDictionary<int, TorrentFilePriority>? FilePriorities = null,
    bool SequentialDownload = false);

public sealed record TorrentProgressSnapshot(
    string DownloadId,
    string Name,
    string InfoHash,
    DownloadStatus Status,
    double ProgressPercent,
    long TotalBytes,
    long DownloadedBytes,
    long UploadedBytes,
    double DownloadRateBps,
    double UploadRateBps,
    int Seeders,
    int Peers,
    double ShareRatio,
    double? ShareRatioLimit);
