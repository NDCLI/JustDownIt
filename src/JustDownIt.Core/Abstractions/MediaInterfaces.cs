using JustDownIt.Core.Models;

namespace JustDownIt.Core.Abstractions;

public interface IMediaEngine
{
    bool IsYtDlpAvailable { get; }
    bool IsFfmpegAvailable { get; }
    Task<MediaInfo> ProbeFormatsAsync(string url, CancellationToken ct = default);
    Task<MediaInfo> ProbeFormatsAsync(
        string url,
        string? cookies,
        string? referer,
        string? userAgent,
        CancellationToken ct = default) => ProbeFormatsAsync(url, ct);
    string BuildDownloadArguments(MediaDownloadRequest request, string? ffmpegDirectory = null);
    Task<DownloadItem> DownloadMediaAsync(
        MediaDownloadRequest request,
        IProgress<MediaProgressUpdate>? progress = null,
        CancellationToken ct = default);
}
