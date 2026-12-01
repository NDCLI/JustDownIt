using System.Diagnostics;
using System.IO.Compression;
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

public interface IMediaToolUpdater
{
    Task<MediaToolStatus> GetYtDlpStatusAsync(CancellationToken ct = default);
    Task<MediaToolStatus> GetFfmpegStatusAsync(CancellationToken ct = default);
    Task<MediaToolUpdateResult> UpdateYtDlpAsync(CancellationToken ct = default);
    Task<MediaToolUpdateResult> UpdateFfmpegAsync(CancellationToken ct = default);
}

/// <summary>
/// Checks installed versions and performs atomic portable installation/updates of yt-dlp.exe
/// and ffmpeg.exe into the application's portable bin/ directory.
/// </summary>
public sealed class MediaToolUpdaterService : IMediaToolUpdater, IDisposable
{
    public const string OfficialYtDlpReleaseUrl = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/yt-dlp.exe";
    public const string OfficialFfmpegEssentialsZipUrl = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    private readonly string _binDirectory;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;
    private readonly string _ytDlpDownloadUrl;
    private readonly string _ffmpegZipUrl;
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
        _ytDlpDownloadUrl = string.IsNullOrWhiteSpace(ytDlpDownloadUrl) ? OfficialYtDlpReleaseUrl : ytDlpDownloadUrl;
        _ffmpegZipUrl = string.IsNullOrWhiteSpace(ffmpegZipUrl) ? OfficialFfmpegEssentialsZipUrl : ffmpegZipUrl;

        _httpClient = httpHandler is not null
            ? new HttpClient(httpHandler, disposeHandler: false)
            : new HttpClient();
        _httpClient.Timeout = TimeSpan.FromMinutes(5);
        _httpClient.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "JustDownIt-ToolUpdater/1.0");
    }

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

    public async Task<MediaToolUpdateResult> UpdateYtDlpAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Directory.CreateDirectory(_binDirectory);

        var tempPath = _ytDlpPath + ".tmp";
        try
        {
            using var response = await _httpClient.GetAsync(
                _ytDlpDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fileStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, FileOptions.Asynchronous))
            {
                await remoteStream.CopyToAsync(fileStream, ct).ConfigureAwait(false);
                await fileStream.FlushAsync(ct).ConfigureAwait(false);
            }

            if (new FileInfo(tempPath).Length == 0)
            {
                TryDeleteFile(tempPath);
                return new MediaToolUpdateResult(false, "Downloaded yt-dlp binary was empty.");
            }

            File.Move(tempPath, _ytDlpPath, overwrite: true);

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

    public async Task<MediaToolUpdateResult> UpdateFfmpegAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        Directory.CreateDirectory(_binDirectory);

        var tempZip = Path.Combine(_binDirectory, "ffmpeg-update-" + Guid.NewGuid().ToString("N") + ".zip");
        var tempFfmpeg = _ffmpegPath + ".tmp";
        var ffprobePath = Path.Combine(_binDirectory, "ffprobe.exe");
        var tempFfprobe = ffprobePath + ".tmp";

        try
        {
            using var response = await _httpClient.GetAsync(
                _ffmpegZipUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            await using (var remoteStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var zipFileStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81_920, FileOptions.Asynchronous))
            {
                await remoteStream.CopyToAsync(zipFileStream, ct).ConfigureAwait(false);
                await zipFileStream.FlushAsync(ct).ConfigureAwait(false);
            }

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
                    }
                    else if (string.Equals(leaf, "ffprobe.exe", StringComparison.OrdinalIgnoreCase) && !extractedFfprobe)
                    {
                        await ExtractEntryAtomicallyAsync(entry, tempFfprobe, ct).ConfigureAwait(false);
                        extractedFfprobe = true;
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
