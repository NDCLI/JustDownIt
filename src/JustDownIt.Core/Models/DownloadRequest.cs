namespace JustDownIt.Core.Models;

public sealed class DownloadRequest
{
    public required string Url { get; init; }
    public required string SaveDirectory { get; init; }
    public string? Filename { get; init; }
    public string QueueId { get; init; } = "main";
    public string Category { get; init; } = "General";
    public int MaxConnections { get; init; } = 8;
    public long SpeedLimitBps { get; init; }
    public IReadOnlyDictionary<string, string>? Headers { get; init; }
    public string? Cookies { get; init; }
    public AuthConfig? Auth { get; init; }
    public ProxyConfig? Proxy { get; init; }
    public HashAlgorithmType? ExpectedHashAlgo { get; init; }
    public string? ExpectedHashValue { get; init; }
    public IReadOnlyList<string>? MirrorUrls { get; init; }
    public bool SequentialMode { get; init; }
    public bool AutoStart { get; init; } = true;
}

public sealed record ProbeResult(
    long TotalBytes,
    bool SupportsRanges,
    string SuggestedFilename,
    string? ETag,
    string? LastModified,
    string? MimeType,
    string FinalUrl,
    string? NegotiatedHttpVersion = null);
