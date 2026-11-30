using System.Diagnostics;
using System.Globalization;
using System.Text;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Media;

public sealed class YtDlpMediaEngine : IMediaEngine
{
    private readonly IDownloadRepository _downloadRepository;
    private readonly string _ytDlpPath;
    private readonly string _ffmpegPath;

    public YtDlpMediaEngine(
        IDownloadRepository downloadRepository,
        string? ytDlpPath = null,
        string? ffmpegPath = null)
    {
        _downloadRepository = downloadRepository ?? throw new ArgumentNullException(nameof(downloadRepository));
        _ytDlpPath = string.IsNullOrWhiteSpace(ytDlpPath) ? AppPaths.GetYtDlpPath() : Path.GetFullPath(ytDlpPath);
        _ffmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? AppPaths.GetFfmpegPath() : Path.GetFullPath(ffmpegPath);
    }

    public bool IsYtDlpAvailable => File.Exists(_ytDlpPath);
    public bool IsFfmpegAvailable => File.Exists(_ffmpegPath);

    public async Task<MediaInfo> ProbeFormatsAsync(string url, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        if (!IsYtDlpAvailable)
        {
            throw new FileNotFoundException($"yt-dlp.exe not found at '{_ytDlpPath}'.", _ytDlpPath);
        }

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _ytDlpPath,
                Arguments = $"-J --no-playlist \"{url}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            }
        };

        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = process.StandardError.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);

        if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
        {
            throw new InvalidOperationException($"yt-dlp probe failed (exit {process.ExitCode}): {stderr}".Trim());
        }

        return YtDlpParser.ParseInfoJson(stdout, url);
    }

    public string BuildDownloadArguments(MediaDownloadRequest request, string? ffmpegDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        var outputTemplate = Path.Combine(Path.GetFullPath(request.SaveDirectory), "%(title)s.%(ext)s");
        var args = new StringBuilder();
        args.Append("--newline --no-playlist ");

        if (!string.IsNullOrWhiteSpace(ffmpegDirectory))
        {
            args.Append(CultureInfo.InvariantCulture, $"--ffmpeg-location \"{ffmpegDirectory}\" ");
        }

        if (!string.IsNullOrWhiteSpace(request.AudioExtractFormat))
        {
            var fmt = request.AudioExtractFormat.Trim().ToLowerInvariant();
            args.Append(CultureInfo.InvariantCulture, $"-x --audio-format {fmt} ");
        }
        else if (!string.IsNullOrWhiteSpace(request.FormatId))
        {
            args.Append(CultureInfo.InvariantCulture, $"-f \"{request.FormatId}+bestaudio/best\" --merge-output-format mkv ");
        }
        else
        {
            args.Append("-f \"bestvideo+bestaudio/best\" --merge-output-format mkv ");
        }

        if (request.EmbedSubtitles)
        {
            var langs = string.IsNullOrWhiteSpace(request.SubtitleLanguages) ? "en" : request.SubtitleLanguages.Trim();
            args.Append(CultureInfo.InvariantCulture, $"--write-subs --sub-langs \"{langs}\" --embed-subs ");
        }

        args.Append(CultureInfo.InvariantCulture, $"-o \"{outputTemplate}\" \"{request.Url}\"");
        return args.ToString();
    }

    public async Task<DownloadItem> DownloadMediaAsync(
        MediaDownloadRequest request,
        IProgress<MediaProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!IsYtDlpAvailable)
        {
            throw new FileNotFoundException($"yt-dlp.exe not found at '{_ytDlpPath}'.", _ytDlpPath);
        }

        Directory.CreateDirectory(request.SaveDirectory);

        var now = DateTimeOffset.UtcNow;
        var item = new DownloadItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Url = request.Url,
            OriginalUrl = request.Url,
            Filename = "Media Stream",
            SaveDirectory = Path.GetFullPath(request.SaveDirectory),
            FinalPath = Path.GetFullPath(request.SaveDirectory),
            TempPath = Path.GetFullPath(request.SaveDirectory),
            Protocol = DownloadProtocol.Media,
            Status = DownloadStatus.Downloading,
            Category = string.IsNullOrWhiteSpace(request.AudioExtractFormat) ? "Video" : "Audio",
            QueueId = "main",
            MediaFormatId = request.FormatId ?? request.AudioExtractFormat,
            CreatedAt = now,
            StartedAt = now,
            UpdatedAt = now
        };

        await _downloadRepository.UpsertAsync(item, ct).ConfigureAwait(false);

        var ffmpegDir = IsFfmpegAvailable ? Path.GetDirectoryName(_ffmpegPath) : null;
        var arguments = BuildDownloadArguments(request, ffmpegDir);

        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = _ytDlpPath,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            }
        };

        try
        {
            process.Start();

            while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                ct.ThrowIfCancellationRequested();

                if (YtDlpParser.TryParseProgressLine(line, out var update) && update is not null)
                {
                    item.TotalBytes = update.TotalBytes ?? item.TotalBytes;
                    item.DownloadedBytes = update.DownloadedBytes ?? item.DownloadedBytes;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    progress?.Report(update);
                    await _downloadRepository.UpdateProgressAsync(item.Id, item.DownloadedBytes, DownloadStatus.Downloading, ct)
                        .ConfigureAwait(false);
                }
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                var err = await process.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
                item.Status = DownloadStatus.Failed;
                item.ErrorMessage = string.IsNullOrWhiteSpace(err) ? $"yt-dlp exited with code {process.ExitCode}." : err.Trim();
            }
            else
            {
                item.Status = DownloadStatus.Completed;
                item.CompletedAt = DateTimeOffset.UtcNow;
            }
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            item.Status = DownloadStatus.Canceled;
        }
        finally
        {
            item.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
        }

        return item;
    }
}
