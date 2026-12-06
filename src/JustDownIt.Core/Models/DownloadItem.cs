namespace JustDownIt.Core.Models;

public sealed class DownloadItem
{
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string OriginalUrl { get; set; } = string.Empty;
    public string Filename { get; set; } = string.Empty;
    public string SaveDirectory { get; set; } = string.Empty;
    public string FinalPath { get; set; } = string.Empty;
    public string TempPath { get; set; } = string.Empty;
    public DownloadProtocol Protocol { get; set; }
    public DownloadStatus Status { get; set; }
    public string Category { get; set; } = "General";
    public string QueueId { get; set; } = "main";
    public long TotalBytes { get; set; } = -1;
    public long DownloadedBytes { get; set; }
    public bool SupportsRanges { get; set; }
    public string? ETag { get; set; }
    public string? LastModified { get; set; }
    public string? MimeType { get; set; }
    public string? HeadersJson { get; set; }
    public string? CookiesJson { get; set; }
    public AuthType AuthType { get; set; }
    public string? AuthPayload { get; set; }
    public string? ProxyJson { get; set; }
    public int MaxConnections { get; set; } = 8;
    public long SpeedLimitBps { get; set; }
    public string? ExpectedHashAlgo { get; set; }
    public string? ExpectedHashValue { get; set; }
    public string? ActualHashValue { get; set; }
    public bool? HashVerified { get; set; }
    public string? MediaFormatId { get; set; }
    public string? TorrentInfoHash { get; set; }
    public string? TorrentSelectedFilesJson { get; set; }
    public string? MirrorUrlsJson { get; set; }
    public bool SequentialMode { get; set; }
    public double? ShareRatioLimit { get; set; }
    public long UploadLimitBps { get; set; }
    public string? ErrorMessage { get; set; }
    public int RetryCount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public DownloadItem ShallowClone() => (DownloadItem)MemberwiseClone();
}
