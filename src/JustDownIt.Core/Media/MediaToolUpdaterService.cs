using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace JustDownIt.Core.Media;

public sealed record MediaToolStatus(
    string ToolName,
    bool IsInstalled,
    string ExecutablePath,
    string? InstalledVersion);

public sealed record MediaToolRemoteCheck(
    string ToolName,
    bool IsInstalled,
    bool IsHealthy,
    string ExecutablePath,
    string? InstalledVersion,
    string? LatestVersion,
    bool IsUpdateAvailable,
    long RemoteSizeBytes = -1,
    string? RemoteFingerprint = null);

public sealed record MediaToolUpdateResult(
    bool Success,
    string Message,
    string? NewVersion = null,
    bool WasAlreadyUpToDate = false);

public sealed record MediaToolDownloadProgress(
    double ProgressPercent,
    long BytesDownloaded,
    long TotalBytes,
    string StatusMessage,
    bool IsIndeterminate = false,
    double SpeedBytesPerSecond = 0,
    TimeSpan? Eta = null);

public interface IMediaToolUpdater
{
    string BinDirectory => AppPaths.GetBinDirectory();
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

    Task<MediaToolUpdateResult> UpdateYtDlpAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        bool forceReinstall,
        CancellationToken ct = default) => UpdateYtDlpAsync(progress, ct);

    Task<MediaToolUpdateResult> UpdateFfmpegAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        bool forceReinstall,
        CancellationToken ct = default) => UpdateFfmpegAsync(progress, ct);

    async Task<MediaToolRemoteCheck> CheckYtDlpUpdateAsync(CancellationToken ct = default)
    {
        var s = await GetYtDlpStatusAsync(ct).ConfigureAwait(false);
        return new MediaToolRemoteCheck(s.ToolName, s.IsInstalled, s.IsInstalled, s.ExecutablePath, s.InstalledVersion, null, !s.IsInstalled);
    }

    async Task<MediaToolRemoteCheck> CheckFfmpegUpdateAsync(CancellationToken ct = default)
    {
        var s = await GetFfmpegStatusAsync(ct).ConfigureAwait(false);
        return new MediaToolRemoteCheck(s.ToolName, s.IsInstalled, s.IsInstalled, s.ExecutablePath, s.InstalledVersion, null, !s.IsInstalled);
    }

    Task<MediaToolUpdateResult> RepairYtDlpAsync(
        IProgress<MediaToolDownloadProgress>? progress = null,
        CancellationToken ct = default) => UpdateYtDlpAsync(progress, forceReinstall: true, ct);

    Task<MediaToolUpdateResult> RepairFfmpegAsync(
        IProgress<MediaToolDownloadProgress>? progress = null,
        CancellationToken ct = default) => UpdateFfmpegAsync(progress, forceReinstall: true, ct);

    Task<MediaToolUpdateResult> UninstallYtDlpAsync(CancellationToken ct = default) =>
        Task.FromResult(new MediaToolUpdateResult(false, "Uninstall is not supported by this updater."));

    Task<MediaToolUpdateResult> UninstallFfmpegAsync(CancellationToken ct = default) =>
        Task.FromResult(new MediaToolUpdateResult(false, "Uninstall is not supported by this updater."));
}

/// <summary>
/// Checks local health and remote GitHub releases, prevents redundant re-downloads when already up-to-date,
/// reports real-time download speed/ETA/progress, and supports repair &amp; clean uninstallation for yt-dlp and FFmpeg.
/// </summary>
public sealed class MediaToolUpdaterService : IMediaToolUpdater, IDisposable
{
    public const string OfficialYtDlpReleaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    public const string OfficialYtDlpApiUrl = "https://api.github.com/repos/yt-dlp/yt-dlp/releases/latest";

    /// <summary>
    /// Primary FFmpeg mirror hosted on GitHub Releases by the yt-dlp project (reliable TLS &amp; CDN, avoids Cloudflare EOF drops).
    /// </summary>
    public const string PrimaryFfmpegZipUrl = "https://github.com/yt-dlp/FFmpeg-Builds/releases/latest/download/ffmpeg-master-latest-win64-gpl.zip";
    public const string PrimaryFfmpegApiUrl = "https://api.github.com/repos/yt-dlp/FFmpeg-Builds/releases/latest";
    public const string SecondaryFfmpegZipUrl = "https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip";
    public const string OfficialFfmpegEssentialsZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    private sealed class InstalledToolManifest
    {
        public ToolManifestEntry? YtDlp { get; set; }
        public ToolManifestEntry? Ffmpeg { get; set; }
    }

    internal sealed class ToolManifestEntry
    {
        public string? InstalledVersion { get; set; }
        public string? LatestReleaseLabel { get; set; }
        public string? RemoteFingerprint { get; set; }
        public long FileLength { get; set; }
        public DateTimeOffset UpdatedAtUtc { get; set; }
    }

    internal sealed record RemoteReleaseProbe(
        string? LatestLabel,
        string? Fingerprint,
        long SizeBytes,
        DateTimeOffset? PublishedAtUtc,
        string? DirectDownloadUrl);

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private static readonly Regex EightDigitDateRegex = new(@"(20\d{2})(\d{2})(\d{2})", RegexOptions.Compiled);

    private readonly string _binDirectory;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;
    private readonly string _ffprobePath;
    private readonly string _manifestPath;
    private readonly bool _useCustomYtDlpUrl;
    private readonly bool _useCustomFfmpegUrl;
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
        _ffprobePath = Path.Combine(_binDirectory, "ffprobe.exe");
        _manifestPath = Path.Combine(_binDirectory, ".media-tools-manifest.json");

        _useCustomYtDlpUrl = !string.IsNullOrWhiteSpace(ytDlpDownloadUrl);
        _useCustomFfmpegUrl = !string.IsNullOrWhiteSpace(ffmpegZipUrl);

        _ytDlpMirrors = _useCustomYtDlpUrl
            ? [ytDlpDownloadUrl!.Trim()]
            : [OfficialYtDlpReleaseUrl];

        _ffmpegMirrors = _useCustomFfmpegUrl
            ? [ffmpegZipUrl!.Trim()]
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

    public string BinDirectory => _binDirectory;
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

    public async Task<MediaToolRemoteCheck> CheckYtDlpUpdateAsync(CancellationToken ct = default)
    {
        var local = await GetYtDlpStatusAsync(ct).ConfigureAwait(false);
        var isHealthy = local.IsInstalled && !string.IsNullOrWhiteSpace(local.InstalledVersion);
        var manifest = LoadManifest();
        var remote = await ProbeRemoteReleaseAsync(
            isYtDlp: true,
            apiUrl: _useCustomYtDlpUrl ? null : OfficialYtDlpApiUrl,
            expectedAssetName: "yt-dlp.exe",
            fallbackHeadUrl: _ytDlpMirrors[0],
            ct).ConfigureAwait(false);

        var isUpToDate = isHealthy && IsToolUpToDate(
            local.InstalledVersion,
            _ytDlpPath,
            manifest.YtDlp,
            remote,
            isFfmpeg: false);

        if (isUpToDate && manifest.YtDlp is null && remote is not null && File.Exists(_ytDlpPath))
        {
            BackfillManifestEntry(isFfmpeg: false, local.InstalledVersion, remote, new FileInfo(_ytDlpPath).Length);
        }

        var updateAvailable = !local.IsInstalled || !isHealthy || (remote is not null && !isUpToDate);
        return new MediaToolRemoteCheck(
            ToolName: "yt-dlp",
            IsInstalled: local.IsInstalled,
            IsHealthy: isHealthy,
            ExecutablePath: _ytDlpPath,
            InstalledVersion: local.InstalledVersion,
            LatestVersion: remote?.LatestLabel,
            IsUpdateAvailable: updateAvailable,
            RemoteSizeBytes: remote?.SizeBytes ?? -1,
            RemoteFingerprint: remote?.Fingerprint);
    }

    public async Task<MediaToolRemoteCheck> CheckFfmpegUpdateAsync(CancellationToken ct = default)
    {
        var local = await GetFfmpegStatusAsync(ct).ConfigureAwait(false);
        var isHealthy = local.IsInstalled && !string.IsNullOrWhiteSpace(local.InstalledVersion);
        var manifest = LoadManifest();
        var remote = await ProbeRemoteReleaseAsync(
            isYtDlp: false,
            apiUrl: _useCustomFfmpegUrl ? null : PrimaryFfmpegApiUrl,
            expectedAssetName: "ffmpeg-master-latest-win64-gpl.zip",
            fallbackHeadUrl: _ffmpegMirrors[0],
            ct).ConfigureAwait(false);

        var isUpToDate = isHealthy && IsToolUpToDate(
            local.InstalledVersion,
            _ffmpegPath,
            manifest.Ffmpeg,
            remote,
            isFfmpeg: true);

        if (isUpToDate && manifest.Ffmpeg is null && remote is not null && File.Exists(_ffmpegPath))
        {
            BackfillManifestEntry(isFfmpeg: true, local.InstalledVersion, remote, new FileInfo(_ffmpegPath).Length);
        }

        var updateAvailable = !local.IsInstalled || !isHealthy || (remote is not null && !isUpToDate);
        return new MediaToolRemoteCheck(
            ToolName: "ffmpeg",
            IsInstalled: local.IsInstalled,
            IsHealthy: isHealthy,
            ExecutablePath: _ffmpegPath,
            InstalledVersion: local.InstalledVersion,
            LatestVersion: remote?.LatestLabel,
            IsUpdateAvailable: updateAvailable,
            RemoteSizeBytes: remote?.SizeBytes ?? -1,
            RemoteFingerprint: remote?.Fingerprint);
    }

    public Task<MediaToolUpdateResult> UpdateYtDlpAsync(CancellationToken ct = default) =>
        UpdateYtDlpAsync(progress: null, forceReinstall: false, ct);

    public Task<MediaToolUpdateResult> UpdateYtDlpAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        CancellationToken ct = default) =>
        UpdateYtDlpAsync(progress, forceReinstall: false, ct);

    public async Task<MediaToolUpdateResult> UpdateYtDlpAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        bool forceReinstall,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Directory.CreateDirectory(_binDirectory);

        RemoteReleaseProbe? remote = null;
        if (!forceReinstall && File.Exists(_ytDlpPath))
        {
            progress?.Report(new MediaToolDownloadProgress(0, 0, -1, "Đang kiểm tra phiên bản mới nhất của yt-dlp...", IsIndeterminate: true));
            var check = await CheckYtDlpUpdateAsync(ct).ConfigureAwait(false);
            if (check.IsInstalled && check.IsHealthy && !check.IsUpdateAvailable)
            {
                var verLabel = check.InstalledVersion ?? check.LatestVersion ?? "latest";
                progress?.Report(new MediaToolDownloadProgress(100, 0, 0, $"yt-dlp đã ở phiên bản mới nhất ({verLabel})."));
                return new MediaToolUpdateResult(
                    true,
                    $"yt-dlp đã ở phiên bản mới nhất ({verLabel}), không cần tải lại.",
                    check.InstalledVersion,
                    WasAlreadyUpToDate: true);
            }

            if (!string.IsNullOrWhiteSpace(check.RemoteFingerprint) || !string.IsNullOrWhiteSpace(check.LatestVersion))
            {
                remote = new RemoteReleaseProbe(check.LatestVersion, check.RemoteFingerprint, check.RemoteSizeBytes, null, null);
            }
        }
        else if (!_useCustomYtDlpUrl)
        {
            remote = await ProbeRemoteReleaseAsync(
                isYtDlp: true,
                apiUrl: OfficialYtDlpApiUrl,
                expectedAssetName: "yt-dlp.exe",
                fallbackHeadUrl: _ytDlpMirrors[0],
                ct).ConfigureAwait(false);
        }

        var tempPath = _ytDlpPath + ".tmp";
        try
        {
            progress?.Report(new MediaToolDownloadProgress(0, 0, -1, "Đang kết nối tải yt-dlp.exe...", IsIndeterminate: true));

            var mirrors = !string.IsNullOrWhiteSpace(remote?.DirectDownloadUrl) && !_useCustomYtDlpUrl
                ? new[] { remote.DirectDownloadUrl }.Concat(_ytDlpMirrors).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : _ytDlpMirrors;

            var (ok, lastError, responseFingerprint) = await DownloadWithMirrorsAndRetriesAsync(
                mirrors,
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

            var downloadedLen = File.Exists(tempPath) ? new FileInfo(tempPath).Length : 0;
            if (downloadedLen == 0)
            {
                TryDeleteFile(tempPath);
                return new MediaToolUpdateResult(false, "Downloaded yt-dlp binary was empty.");
            }

            File.Move(tempPath, _ytDlpPath, overwrite: true);
            progress?.Report(new MediaToolDownloadProgress(98, downloadedLen, downloadedLen, "Đang xác minh tệp thực thi yt-dlp.exe..."));

            var status = await GetYtDlpStatusAsync(ct).ConfigureAwait(false);
            SaveManifestEntry(
                isFfmpeg: false,
                installedVersion: status.InstalledVersion,
                latestLabel: remote?.LatestLabel ?? status.InstalledVersion,
                fingerprint: remote?.Fingerprint ?? responseFingerprint,
                fileLength: downloadedLen);

            progress?.Report(new MediaToolDownloadProgress(100, downloadedLen, downloadedLen, "Hoàn tất cài đặt yt-dlp."));

            var actionLabel = forceReinstall ? "repaired & verified" : "updated";
            return new MediaToolUpdateResult(
                true,
                string.IsNullOrWhiteSpace(status.InstalledVersion)
                    ? "yt-dlp installed to bin/yt-dlp.exe."
                    : $"yt-dlp {actionLabel} ({status.InstalledVersion}).",
                status.InstalledVersion);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            TryDeleteFile(tempPath);
            return new MediaToolUpdateResult(false, $"yt-dlp update failed: {ex.Message}");
        }
    }

    public Task<MediaToolUpdateResult> UpdateFfmpegAsync(CancellationToken ct = default) =>
        UpdateFfmpegAsync(progress: null, forceReinstall: false, ct);

    public Task<MediaToolUpdateResult> UpdateFfmpegAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        CancellationToken ct = default) =>
        UpdateFfmpegAsync(progress, forceReinstall: false, ct);

    public async Task<MediaToolUpdateResult> UpdateFfmpegAsync(
        IProgress<MediaToolDownloadProgress>? progress,
        bool forceReinstall,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Directory.CreateDirectory(_binDirectory);

        RemoteReleaseProbe? remote = null;
        if (!forceReinstall && File.Exists(_ffmpegPath))
        {
            progress?.Report(new MediaToolDownloadProgress(0, 0, -1, "Đang kiểm tra phiên bản mới nhất của FFmpeg...", IsIndeterminate: true));
            var check = await CheckFfmpegUpdateAsync(ct).ConfigureAwait(false);
            if (check.IsInstalled && check.IsHealthy && !check.IsUpdateAvailable)
            {
                var verLabel = check.InstalledVersion ?? check.LatestVersion ?? "latest";
                progress?.Report(new MediaToolDownloadProgress(100, 0, 0, $"FFmpeg đã ở phiên bản mới nhất ({verLabel})."));
                return new MediaToolUpdateResult(
                    true,
                    $"FFmpeg đã ở phiên bản mới nhất ({verLabel}), không cần tải lại.",
                    check.InstalledVersion,
                    WasAlreadyUpToDate: true);
            }

            if (!string.IsNullOrWhiteSpace(check.RemoteFingerprint) || !string.IsNullOrWhiteSpace(check.LatestVersion))
            {
                remote = new RemoteReleaseProbe(check.LatestVersion, check.RemoteFingerprint, check.RemoteSizeBytes, null, null);
            }
        }
        else if (!_useCustomFfmpegUrl)
        {
            remote = await ProbeRemoteReleaseAsync(
                isYtDlp: false,
                apiUrl: PrimaryFfmpegApiUrl,
                expectedAssetName: "ffmpeg-master-latest-win64-gpl.zip",
                fallbackHeadUrl: _ffmpegMirrors[0],
                ct).ConfigureAwait(false);
        }

        var tempZip = Path.Combine(_binDirectory, "ffmpeg-update-" + Guid.NewGuid().ToString("N") + ".zip");
        var tempFfmpeg = _ffmpegPath + ".tmp";
        var tempFfprobe = _ffprobePath + ".tmp";

        try
        {
            progress?.Report(new MediaToolDownloadProgress(0, 0, -1, "Đang kết nối máy chủ tải FFmpeg...", IsIndeterminate: true));

            var mirrors = !string.IsNullOrWhiteSpace(remote?.DirectDownloadUrl) && !_useCustomFfmpegUrl
                ? new[] { remote.DirectDownloadUrl }.Concat(_ffmpegMirrors).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                : _ffmpegMirrors;

            var (ok, lastError, responseFingerprint) = await DownloadWithMirrorsAndRetriesAsync(
                mirrors,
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
                File.Move(tempFfprobe, _ffprobePath, overwrite: true);
            }

            var ffmpegSize = File.Exists(_ffmpegPath) ? new FileInfo(_ffmpegPath).Length : 0;
            var status = await GetFfmpegStatusAsync(ct).ConfigureAwait(false);
            SaveManifestEntry(
                isFfmpeg: true,
                installedVersion: status.InstalledVersion,
                latestLabel: remote?.LatestLabel ?? status.InstalledVersion,
                fingerprint: remote?.Fingerprint ?? responseFingerprint,
                fileLength: ffmpegSize);

            progress?.Report(new MediaToolDownloadProgress(100, ffmpegSize, ffmpegSize, "Hoàn tất cài đặt FFmpeg.", IsIndeterminate: false));

            var actionLabel = forceReinstall ? "repaired & verified" : "updated";
            return new MediaToolUpdateResult(
                true,
                string.IsNullOrWhiteSpace(status.InstalledVersion)
                    ? "FFmpeg installed to bin/ffmpeg.exe."
                    : $"FFmpeg {actionLabel} ({status.InstalledVersion}).",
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

    public async Task<MediaToolUpdateResult> RepairYtDlpAsync(
        IProgress<MediaToolDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        CleanupTempFiles("yt-dlp.exe.tmp");
        return await UpdateYtDlpAsync(progress, forceReinstall: true, ct).ConfigureAwait(false);
    }

    public async Task<MediaToolUpdateResult> RepairFfmpegAsync(
        IProgress<MediaToolDownloadProgress>? progress = null,
        CancellationToken ct = default)
    {
        CleanupTempFiles("ffmpeg.exe.tmp", "ffprobe.exe.tmp", "ffmpeg-update-*.zip");
        return await UpdateFfmpegAsync(progress, forceReinstall: true, ct).ConfigureAwait(false);
    }

    public Task<MediaToolUpdateResult> UninstallYtDlpAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        try
        {
            var removedAny = false;
            if (File.Exists(_ytDlpPath))
            {
                File.Delete(_ytDlpPath);
                removedAny = true;
            }

            TryDeleteFile(_ytDlpPath + ".tmp");
            ClearManifestEntry(isFfmpeg: false);

            return Task.FromResult(new MediaToolUpdateResult(
                true,
                removedAny ? "Đã gỡ bỏ yt-dlp.exe khỏi thư mục bin/." : "yt-dlp.exe chưa được cài đặt."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new MediaToolUpdateResult(
                false,
                $"Không thể gỡ yt-dlp.exe (tệp có thể đang được sử dụng bởi tiến trình tải video): {ex.Message}"));
        }
    }

    public Task<MediaToolUpdateResult> UninstallFfmpegAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        try
        {
            var removedAny = false;
            if (File.Exists(_ffmpegPath))
            {
                File.Delete(_ffmpegPath);
                removedAny = true;
            }

            if (File.Exists(_ffprobePath))
            {
                File.Delete(_ffprobePath);
                removedAny = true;
            }

            CleanupTempFiles("ffmpeg.exe.tmp", "ffprobe.exe.tmp", "ffmpeg-update-*.zip");
            ClearManifestEntry(isFfmpeg: true);

            return Task.FromResult(new MediaToolUpdateResult(
                true,
                removedAny ? "Đã gỡ bỏ FFmpeg & FFprobe khỏi thư mục bin/." : "FFmpeg chưa được cài đặt."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new MediaToolUpdateResult(
                false,
                $"Không thể gỡ FFmpeg (tệp có thể đang được sử dụng): {ex.Message}"));
        }
    }

    private async Task<RemoteReleaseProbe?> ProbeRemoteReleaseAsync(
        bool isYtDlp,
        string? apiUrl,
        string expectedAssetName,
        string fallbackHeadUrl,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(apiUrl))
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl)
                {
                    Version = HttpVersion.Version11,
                    VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
                };
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                using var res = await _httpClient.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                if (res.IsSuccessStatusCode)
                {
                    var json = await res.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    var parsed = ParseGitHubReleaseJson(json, expectedAssetName, isYtDlp);
                    if (parsed is not null)
                    {
                        return parsed;
                    }
                }
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Fall back to lightweight HEAD probe below.
            }
        }

        // Lightweight HEAD fallback (ETag / Last-Modified / Content-Length)
        try
        {
            using var headReq = new HttpRequestMessage(HttpMethod.Head, fallbackHeadUrl)
            {
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
            };
            using var headRes = await _httpClient.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (headRes.IsSuccessStatusCode)
            {
                var etag = headRes.Headers.ETag?.Tag;
                var lastMod = headRes.Content.Headers.LastModified;
                var len = headRes.Content.Headers.ContentLength ?? -1L;
                var fp = BuildHeadFingerprint(etag, lastMod, len);
                var label = lastMod.HasValue ? lastMod.Value.UtcDateTime.ToString("yyyy.MM.dd", CultureInfo.InvariantCulture) : null;
                return new RemoteReleaseProbe(label, fp, len, lastMod, fallbackHeadUrl);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Offline or server blocks HEAD.
        }

        return null;
    }

    internal static bool IsToolUpToDate(
        string? installedVersion,
        string executablePath,
        ToolManifestEntry? manifestEntry,
        RemoteReleaseProbe? remote,
        bool isFfmpeg)
    {
        if (remote is null || string.IsNullOrWhiteSpace(installedVersion) || !File.Exists(executablePath))
        {
            return false;
        }

        // 1. Exact fingerprint match against local manifest (covers tag + asset updated_at + size + ETag)
        var currentFileLen = new FileInfo(executablePath).Length;
        if (manifestEntry is not null &&
            manifestEntry.FileLength == currentFileLen &&
            !string.IsNullOrWhiteSpace(manifestEntry.RemoteFingerprint) &&
            !string.IsNullOrWhiteSpace(remote.Fingerprint) &&
            string.Equals(manifestEntry.RemoteFingerprint, remote.Fingerprint, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 2. Direct version string equality (ideal for yt-dlp e.g. 2026.12.06 == 2026.12.06)
        if (!string.IsNullOrWhiteSpace(remote.LatestLabel) &&
            string.Equals(NormalizeVersionToken(installedVersion), NormalizeVersionToken(remote.LatestLabel), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 3. For FFmpeg builds (e.g. N-123456-gabc-20261208 vs autobuild published 2026-12-08):
        //    compare the embedded YYYYMMDD build date against the remote release date (within 1 day timezone tolerance).
        if (isFfmpeg && remote.PublishedAtUtc.HasValue)
        {
            var localDate = TryExtractBuildDateUtc(installedVersion);
            if (localDate.HasValue && localDate.Value >= remote.PublishedAtUtc.Value.UtcDateTime.Date.AddDays(-1))
            {
                return true;
            }
        }

        return false;
    }

    private static RemoteReleaseProbe? ParseGitHubReleaseJson(string json, string expectedAssetName, bool isYtDlp)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var tag = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString()?.Trim() : null;
        var name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString()?.Trim() : null;
        DateTimeOffset? publishedAt = null;
        if (root.TryGetProperty("published_at", out var pubEl) &&
            DateTimeOffset.TryParse(pubEl.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedPub))
        {
            publishedAt = parsedPub;
        }

        string? assetUpdatedAt = null;
        long assetSize = -1;
        string? assetDownloadUrl = null;
        string? assetDigest = null;

        if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in assetsEl.EnumerateArray())
            {
                var assetName = asset.TryGetProperty("name", out var an) ? an.GetString() : null;
                if (!string.Equals(assetName, expectedAssetName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                assetUpdatedAt = asset.TryGetProperty("updated_at", out var ua) ? ua.GetString() : null;
                if (asset.TryGetProperty("size", out var sz) && sz.TryGetInt64(out var parsedSz))
                {
                    assetSize = parsedSz;
                }

                assetDownloadUrl = asset.TryGetProperty("browser_download_url", out var dl) ? dl.GetString() : null;
                assetDigest = asset.TryGetProperty("digest", out var dg) ? dg.GetString() : null;
                if (DateTimeOffset.TryParse(assetUpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedAssetDate))
                {
                    publishedAt = parsedAssetDate;
                }

                break;
            }
        }

        string? label;
        if (isYtDlp)
        {
            label = !string.IsNullOrWhiteSpace(tag) ? tag : name;
        }
        else
        {
            label = publishedAt.HasValue
                ? publishedAt.Value.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                : (!string.IsNullOrWhiteSpace(tag) && !string.Equals(tag, "latest", StringComparison.OrdinalIgnoreCase) ? tag : name);
        }

        var fp = $"{tag ?? "latest"}|{assetDigest ?? assetUpdatedAt ?? publishedAt?.ToString("O") ?? ""}|{assetSize}";
        return new RemoteReleaseProbe(label, fp, assetSize, publishedAt, assetDownloadUrl);
    }

    private static DateTime? TryExtractBuildDateUtc(string version)
    {
        var m = EightDigitDateRegex.Match(version);
        if (!m.Success)
        {
            return null;
        }

        if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var year) &&
            int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var month) &&
            int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var day) &&
            month is >= 1 and <= 12 &&
            day is >= 1 and <= 31)
        {
            try
            {
                return new DateTime(year, month, day, 0, 0, 0, DateTimeKind.Utc);
            }
            catch (ArgumentOutOfRangeException)
            {
                return null;
            }
        }

        return null;
    }

    private static string NormalizeVersionToken(string value) =>
        value.Trim().TrimStart('v', 'V');

    private static string? BuildHeadFingerprint(string? etag, DateTimeOffset? lastMod, long length)
    {
        if (string.IsNullOrWhiteSpace(etag) && !lastMod.HasValue && length <= 0)
        {
            return null;
        }

        return $"head|{etag ?? ""}|{lastMod?.UtcDateTime.ToString("O") ?? ""}|{length}";
    }

    private async Task<(bool Succeeded, string LastError, string? ResponseFingerprint)> DownloadWithMirrorsAndRetriesAsync(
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
                    var responseFingerprint = BuildHeadFingerprint(
                        response.Headers.ETag?.Tag,
                        response.Content.Headers.LastModified,
                        totalBytes);

                    long totalRead = 0;
                    long lastWindowBytes = 0;
                    double smoothedSpeedBps = 0;
                    var sw = Stopwatch.StartNew();
                    var lastSampleMs = 0L;
                    var buffer = new byte[65_536];

                    await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                    await using (var fileStream = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, FileOptions.Asynchronous))
                    {
                        int bytesRead;
                        while ((bytesRead = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                        {
                            await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                            totalRead += bytesRead;

                            var elapsedMs = sw.ElapsedMilliseconds;
                            var deltaMs = elapsedMs - lastSampleMs;
                            if (progress is not null && (deltaMs >= 150 || (totalBytes > 0 && totalRead >= totalBytes)))
                            {
                                var deltaBytes = totalRead - lastWindowBytes;
                                if (deltaMs > 0)
                                {
                                    var instantBps = (deltaBytes * 1000.0) / deltaMs;
                                    smoothedSpeedBps = smoothedSpeedBps <= 0
                                        ? instantBps
                                        : (0.35 * instantBps) + (0.65 * smoothedSpeedBps);
                                }

                                lastSampleMs = elapsedMs;
                                lastWindowBytes = totalRead;

                                TimeSpan? eta = totalBytes > 0 && smoothedSpeedBps > 1024
                                    ? TimeSpan.FromSeconds(Math.Max(0, (totalBytes - totalRead) / smoothedSpeedBps))
                                    : null;

                                var speedLabel = FormatSpeedShort(smoothedSpeedBps);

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
                                        $"Đang tải {toolLabel} ({mirrorHost}): {dlMb:0.1} / {totMb:0.1} MB · {speedLabel}",
                                        IsIndeterminate: false,
                                        SpeedBytesPerSecond: smoothedSpeedBps,
                                        Eta: eta));
                                }
                                else
                                {
                                    var dlMb = totalRead / 1_048_576.0;
                                    progress.Report(new MediaToolDownloadProgress(
                                        0,
                                        totalRead,
                                        -1,
                                        $"Đang tải {toolLabel} ({mirrorHost}): {dlMb:0.1} MB · {speedLabel}",
                                        IsIndeterminate: true,
                                        SpeedBytesPerSecond: smoothedSpeedBps,
                                        Eta: null));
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

                    return (true, string.Empty, responseFingerprint);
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

        return (false, lastError, null);
    }

    private static string FormatSpeedShort(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0) return "0 KB/s";
        if (bytesPerSecond >= 1_048_576) return $"{bytesPerSecond / 1_048_576.0:0.1} MB/s";
        return $"{bytesPerSecond / 1024.0:0.0} KB/s";
    }

    private InstalledToolManifest LoadManifest()
    {
        try
        {
            if (File.Exists(_manifestPath))
            {
                var json = File.ReadAllText(_manifestPath);
                return JsonSerializer.Deserialize<InstalledToolManifest>(json, ManifestJsonOptions) ?? new InstalledToolManifest();
            }
        }
        catch (Exception)
        {
            // Ignore malformed manifest; recreated on next save.
        }

        return new InstalledToolManifest();
    }

    private void SaveManifestEntry(bool isFfmpeg, string? installedVersion, string? latestLabel, string? fingerprint, long fileLength)
    {
        try
        {
            Directory.CreateDirectory(_binDirectory);
            var manifest = LoadManifest();
            var entry = new ToolManifestEntry
            {
                InstalledVersion = installedVersion,
                LatestReleaseLabel = latestLabel,
                RemoteFingerprint = fingerprint,
                FileLength = fileLength,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            };

            if (isFfmpeg)
            {
                manifest.Ffmpeg = entry;
            }
            else
            {
                manifest.YtDlp = entry;
            }

            File.WriteAllText(_manifestPath, JsonSerializer.Serialize(manifest, ManifestJsonOptions), Encoding.UTF8);
        }
        catch (IOException)
        {
            // Best-effort manifest persistence.
        }
    }

    private void BackfillManifestEntry(bool isFfmpeg, string? installedVersion, RemoteReleaseProbe remote, long fileLength) =>
        SaveManifestEntry(isFfmpeg, installedVersion, remote.LatestLabel, remote.Fingerprint, fileLength);

    private void ClearManifestEntry(bool isFfmpeg)
    {
        try
        {
            if (!File.Exists(_manifestPath))
            {
                return;
            }

            var manifest = LoadManifest();
            if (isFfmpeg)
            {
                manifest.Ffmpeg = null;
            }
            else
            {
                manifest.YtDlp = null;
            }

            File.WriteAllText(_manifestPath, JsonSerializer.Serialize(manifest, ManifestJsonOptions), Encoding.UTF8);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    private void CleanupTempFiles(params string[] patterns)
    {
        if (!Directory.Exists(_binDirectory))
        {
            return;
        }

        foreach (var pattern in patterns)
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_binDirectory, pattern))
                {
                    TryDeleteFile(file);
                }
            }
            catch (IOException)
            {
                // Ignore enumeration issues.
            }
        }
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
