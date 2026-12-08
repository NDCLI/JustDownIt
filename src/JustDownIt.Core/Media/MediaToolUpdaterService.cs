using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace JustDownIt.Core.Media;

public sealed record MediaToolStatus(
    string ToolName,
    bool IsInstalled,
    string ExecutablePath,
    string? InstalledVersion);

public sealed record MediaToolUpdateResult(
    bool Success,
    string Message,
    string? NewVersion = null);

public sealed record MediaToolDownloadProgress(
    double ProgressPercent,
    long BytesDownloaded,
    long TotalBytes,
    string StatusMessage,
    bool IsIndeterminate = false);

public interface IMediaToolUpdater
{
    Task<MediaToolStatus> GetYtDlpStatusAsync(CancellationToken ct = default);
    Task<MediaToolStatus> GetFfmpegStatusAsync(CancellationToken ct = default);
    Task<MediaToolUpdateResult> UpdateYtDlpAsync(CancellationToken ct = default);
    Task<MediaToolUpdateResult> UpdateFfmpegAsync(CancellationToken ct = default);

    Task<MediaToolUpdateResult> UpdateYtDlpAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        CancellationToken ct = default) => UpdateYtDlpAsync(ct);

    Task<MediaToolUpdateResult> UpdateFfmpegAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        CancellationToken ct = default) => UpdateFfmpegAsync(ct);
}

/// <summary>
/// Checks installed versions and performs resilient, multi-mirror atomic portable installation/updates
/// of yt-dlp.exe and ffmpeg.exe into the application's portable bin/ directory with live progress reporting.
/// </summary>
public sealed class MediaToolUpdaterService : IMediaToolUpdater, IDisposable
{
    public const string OfficialYtDlpReleaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";

    /// <summary>
    /// Primary FFmpeg mirror hosted on GitHub Releases by the yt-dlp project (reliable TLS &amp; CDN, avoids Cloudflare EOF drops).
    /// </summary>
    public const string PrimaryFfmpegZipUrl = "https://github.com/yt-dlp/FFmpeg-Builds/releases/latest/download/ffmpeg-master-latest-win64-gpl.zip";
    public const string SecondaryFfmpegZipUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";
    public const string OfficialFfmpegEssentialsZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    private readonly string _binDirectory;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;
    private readonly IReadOnlyList<string> _ytDlpMirrors;
    private readonly IReadOnlyList<string> _ffmpegMirrors;
    private readonly HttpClient _httpClient;
    private int _disposed;

    public MediaToolUpdaterService(
        string? baseDirectoryOverride = null,
        HttpMessageHandler? httpHandler = null,
        string? ytDlpDownloadUrl = null,
        string? ffmpegZipUrl = null)
    {
        _binDirectory = AppPaths.GetBinDirectory(baseDirectoryOverride);
        _ytDlpPath = AppPaths.GetYtDlpPath(baseDirectoryOverride);
        _ffmpegPath = AppPaths.GetFfmpegPath(baseDirectoryOverride);

        _ytDlpMirrors = !string.IsNullOrWhiteSpace(ytDlpDownloadUrl)
            ? [ytDlpDownloadUrl.Trim()]
            : [OfficialYtDlpReleaseUrl];

        _ffmpegMirrors = !string.IsNullOrWhiteSpace(ffmpegZipUrl)
            ? [ffmpegZipUrl.Trim()]
            : [PrimaryFfmpegZipUrl, SecondaryFfmpegZipUrl, OfficialFfmpegEssentialsZipUrl];

        if (httpHandler is not null)
        {
            _httpClient = new HttpClient(httpHandler, disposeHandler: false);
        }
        else
        {
            var socketsHandler = new SocketsHttpHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10,
                ConnectTimeout = TimeSpan.FromSeconds(25),
                PooledConnectionLifetime = TimeSpan.FromMinutes(3),
                PooledConnectionIdleTimeout = TimeSpan.FromSeconds(45),
                KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
                KeepAlivePingDelay = TimeSpan.FromSeconds(20),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(10)
            };
            _httpClient = new HttpClient(socketsHandler, disposeHandler: true);
        }

        _httpClient.Timeout = TimeSpan.FromMinutes(10);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) JustDownIt/0.2");
    }

    public IReadOnlyList<string> FfmpegMirrorUrls => _ffmpegMirrors;

    public async Task<MediaToolStatus> GetYtDlpStatusAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_ytDlpPath))
        {
            return new MediaToolStatus("yt-dlp", false, _ytDlpPath, null);
        }

        var version = await TryReadVersionLineAsync(_ytDlpPath, ["--version"], ct).ConfigureAwait(false);
        return new MediaToolStatus("yt-dlp", true, _ytDlpPath, version);
    }

    public async Task<MediaToolStatus> GetFfmpegStatusAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_ffmpegPath))
        {
            return new MediaToolStatus("ffmpeg", false, _ffmpegPath, null);
        }

        var line = await TryReadVersionLineAsync(_ffmpegPath, ["-version"], ct).ConfigureAwait(false);
        return new MediaToolStatus("ffmpeg", true, _ffmpegPath, ParseFfmpegVersion(line));
    }

    public Task<MediaToolUpdateResult> UpdateYtDlpAsync(CancellationToken ct = default) =>
        UpdateYtDlpAsync(progress: null, ct);

    public async Task<MediaToolUpdateResult> UpdateYtDlpAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Directory.CreateDirectory(_binDirectory);

        var tempPath = _ytDlpPath + ".tmp";
        try
        {
            progress?.Report(new MediaToolDownloadProgress(0, 0, -1, "Đang kết nối tải yt-dlp.exe...", IsIndeterminate: true));

            var (ok, lastError) = await DownloadWithMirrorsAndRetriesAsync(
                _ytDlpMirrors,
                tempPath,
                "yt-dlp",
                progress,
                downloadWeight: 0.95,
                ct).ConfigureAwait(false);

            if (!ok)
            {
                TryDeleteFile(tempPath);
                return new MediaToolUpdateResult(false, $"yt-dlp update failed: {lastError}");
            }

            if (!File.Exists(tempPath) || new FileInfo(tempPath).Length == 0)
            {
                TryDeleteFile(tempPath);
                return new MediaToolUpdateResult(false, "Downloaded yt-dlp binary was empty.");
            }

            File.Move(tempPath, _ytDlpPath, overwrite: true);
            progress?.Report(new MediaToolDownloadProgress(100, new FileInfo(_ytDlpPath).Length, new FileInfo(_ytDlpPath).Length, "Hoàn tất cài đặt yt-dlp."));

            var status = await GetYtDlpStatusAsync(ct).ConfigureAwait(false);
            return new MediaToolUpdateResult(
                true,
                string.IsNullOrWhiteSpace(status.InstalledVersion)
                    ? "yt-dlp installed to bin/yt-dlp.exe."
                    : $"yt-dlp updated to {status.InstalledVersion}.",
                status.InstalledVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            return new MediaToolUpdateResult(false, $"yt-dlp update failed: {ex.Message}");
        }
    }

    public Task<MediaToolUpdateResult> UpdateFfmpegAsync(CancellationToken ct = default) =>
        UpdateFfmpegAsync(progress: null, ct);

    public async Task<MediaToolUpdateResult> UpdateFfmpegAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Directory.CreateDirectory(_binDirectory);

        var tempZip = Path.Combine(_binDirectory, "ffmpeg-update-" + Guid.NewGuid().ToString("N") + ".zip");
        var tempFfmpeg = _ffmpegPath + ".tmp";
        var ffprobePath = Path.Combine(_binDirectory, "ffprobe.exe");
        var tempFfprobe = ffprobePath + ".tmp";

        try
        {
            progress?.Report(new MediaToolDownloadProgress(0, 0, -1, "Đang kết nối máy chủ tải FFmpeg...", IsIndeterminate: true));

            var (ok, lastError) = await DownloadWithMirrorsAndRetriesAsync(
                _ffmpegMirrors,
                tempZip,
                "FFmpeg",
                progress,
                downloadWeight: 0.88,
                ct).ConfigureAwait(false);

            if (!ok)
            {
                return new MediaToolUpdateResult(false, $"FFmpeg update failed: {lastError}");
            }

            progress?.Report(new MediaToolDownloadProgress(90, 0, -1, "Đang giải nén ffmpeg.exe & ffprobe.exe...", IsIndeterminate: true));

            var extractedFfmpeg = false;
            var extractedFfprobe = false;

            using (var archive = ZipFile.OpenRead(tempZip))
            {
                foreach (var entry in archive.Entries)
                {
                    var leaf = Path.GetFileName(entry.FullName);
                    if (string.Equals(leaf, "ffmpeg.exe", StringComparison.OrdinalIgnoreCase) && !extractedFfmpeg)
                    {
                        await ExtractEntryAtomicallyAsync(entry, tempFfmpeg, ct).ConfigureAwait(false);
                        extractedFfmpeg = true;
                        progress?.Report(new MediaToolDownloadProgress(95, 0, -1, "Đã giải nén ffmpeg.exe...", IsIndeterminate: false));
                    }
                    else if (string.Equals(leaf, "ffprobe.exe", StringComparison.OrdinalIgnoreCase) && !extractedFfprobe)
                    {
                        await ExtractEntryAtomicallyAsync(entry, tempFfprobe, ct).ConfigureAwait(false);
                        extractedFfprobe = true;
                        progress?.Report(new MediaToolDownloadProgress(98, 0, -1, "Đã giải nén ffprobe.exe...", IsIndeterminate: false));
                    }
                }
            }

            if (!extractedFfmpeg)
            {
                TryDeleteFile(tempFfmpeg);
                TryDeleteFile(tempFfprobe);
                return new MediaToolUpdateResult(false, "Archive did not contain ffmpeg.exe.");
            }

            File.Move(tempFfmpeg, _ffmpegPath, overwrite: true);
            if (extractedFfprobe && File.Exists(tempFfprobe))
            {
                File.Move(tempFfprobe, ffprobePath, overwrite: true);
            }

            progress?.Report(new MediaToolDownloadProgress(100, 0, -1, "Hoàn tất cài đặt FFmpeg.", IsIndeterminate: false));

            var status = await GetFfmpegStatusAsync(ct).ConfigureAwait(false);
            return new MediaToolUpdateResult(
                true,
                string.IsNullOrWhiteSpace(status.InstalledVersion)
                    ? "FFmpeg installed to bin/ffmpeg.exe."
                    : $"FFmpeg updated to {status.InstalledVersion}.",
                status.InstalledVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteFile(tempFfmpeg);
            TryDeleteFile(tempFfprobe);
            return new MediaToolUpdateResult(false, $"FFmpeg update failed: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(tempZip);
        }
    }

    private async Task<(bool Succeeded, string LastError)> DownloadWithMirrorsAndRetriesAsync(
        IReadOnlyList<string> mirrors,
        string destinationPath,
        string toolLabel,
        IProgress<MediaToolDownloadProgress>? progress,
        double downloadWeight,
        CancellationToken ct)
    {
        var lastError = "Unknown network error.";
        const int maxAttemptsPerMirror = 2;

        for (var mirrorIdx = 0; mirrorIdx < mirrors.Count; mirrorIdx++)
        {
            var url = mirrors[mirrorIdx];
            var mirrorHost = Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url;

            for (var attempt = 1; attempt <= maxAttemptsPerMirror; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                TryDeleteFile(destinationPath);

                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url)
                    {
                        Version = HttpVersion.Version11,
                        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                    };
                    request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));

                    using var response = await _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        ct).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    var totalBytes = response.Content.Headers.ContentLength ?? -1L;
                    long totalRead = 0;
                    var buffer = new byte[65_536];
                    var lastReportTick = 0L;

                    await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, FileOptions.Asynchronous))
                    {
                        int bytesRead;
                        while ((bytesRead = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                            totalRead += bytesRead;

                            var nowTick = Environment.TickCount64;
                            if (progress is not null && (nowTick - lastReportTick >= 120 || (totalBytes > 0 && totalRead >= totalBytes)))
                            {
                                lastReportTick = nowTick;
                                if (totalBytes > 0)
                                {
                                    var rawRatio = Math.Clamp((double)totalRead / totalBytes, 0.0, 1.0);
                                    var pct = rawRatio * 100.0 * downloadWeight;
                                    var dlMb = totalRead / 1_048_576.0;
                                    var totMb = totalBytes / 1_048_576.0;
                                    progress.Report(new MediaToolDownloadProgress(
                                        pct,
                                        totalRead,
                                        totalBytes,
                                        $"Đang tải {toolLabel} ({mirrorHost}): {dlMb:0.1} / {totMb:0.1} MB ({rawRatio * 100.0:0}%)"));
                                }
                                else
                                {
                                    var dlMb = totalRead / 1_048_576.0;
                                    progress.Report(new MediaToolDownloadProgress(
                                        0,
                                        totalRead,
                                        -1,
                                        $"Đang tải {toolLabel} ({mirrorHost}): {dlMb:0.1} MB...",
                                        IsIndeterminate: true));
                                }
                            }
                        }

                        await fileStream.FlushAsync(ct).ConfigureAwait(false);
                    }

                    if (totalBytes > 0 && totalRead < totalBytes)
                    {
                        throw new IOException($"Incomplete transfer from {mirrorHost}: received {totalRead:N0} / {totalBytes:N0} bytes.");
                    }

                    if (totalRead == 0)
                    {
                        throw new IOException($"Received 0 bytes from {mirrorHost}.");
                    }

                    return (true, string.Empty);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lastError = $"{mirrorHost}: {ex.Message}";
                    TryDeleteFile(destinationPath);

                    if (attempt < maxAttemptsPerMirror)
                    {
                        progress?.Report(new MediaToolDownloadProgress(
                            0,
                            0,
                            -1,
                            $"Kết nối {mirrorHost} bị gián đoạn — đang thử lại ({attempt + 1}/{maxAttemptsPerMirror})...",
                            IsIndeterminate: true));
                        await Task.Delay(TimeSpan.FromMilliseconds(750 * attempt), ct).ConfigureAwait(false);
                    }
                    else if (mirrorIdx + 1 < mirrors.Count)
                    {
                        progress?.Report(new MediaToolDownloadProgress(
                            0,
                            0,
                            -1,
                            $"Máy chủ {mirrorHost} lỗi — đang chuyển sang máy chủ dự phòng...",
                            IsIndeterminate: true));
                    }
                }
            }
        }

        return (false, lastError);
    }

    internal static string? ParseFfmpegVersion(string? firstLine)
    {
        if (string.IsNullOrWhiteSpace(firstLine))
        {
            return null;
        }

        const string prefix = "ffmpeg version ";
        var trimmed = firstLine.Trim();
        if (trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var rest = trimmed[prefix.Length..].Trim();
            var spaceIdx = rest.IndexOf(' ', StringComparison.Ordinal);
            return spaceIdx > 0 ? rest[..spaceIdx] : rest;
        }

        return trimmed;
    }

    private static async Task ExtractEntryAtomicallyAsync(ZipArchiveEntry entry, string tempDestination, CancellationToken ct)
    {
        await using var entryStream = entry.Open();
        await using var destStream = new FileStream(tempDestination, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, FileOptions.Asynchronous);
        await entryStream.CopyToAsync(destStream, ct).ConfigureAwait(false);
        await destStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string?> TryReadVersionLineAsync(string exePath, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var arg in arguments)
            {
                psi.ArgumentList.Add(arg);
            }

            using var process = new Process { StartInfo = psi };
            if (!process.Start())
            {
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));

            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);

            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return null;
            }

            using var reader = new StringReader(stdout);
            return reader.ReadLine()?.Trim();
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _httpClient.Dispose();
        }
    }
}
