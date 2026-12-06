using System.Diagnostics;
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

    private static readonly HashSet<string> AllowedAudioFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "flac", "m4a", "wav", "ogg", "opus", "aac"
    };

    public async Task<MediaInfo> ProbeFormatsAsync(string url, CancellationToken ct = default)
    {
        var validatedUrl = ValidateHttpUrl(url);
        if (!IsYtDlpAvailable)
        {
            throw new FileNotFoundException($"yt-dlp.exe not found at '{_ytDlpPath}'.", _ytDlpPath);
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _ytDlpPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        startInfo.ArgumentList.Add("-J");
        startInfo.ArgumentList.Add("--no-playlist");
        startInfo.ArgumentList.Add("--");
        startInfo.ArgumentList.Add(validatedUrl);

        using var process = new Process { StartInfo = startInfo };

        try
        {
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

            return YtDlpParser.ParseInfoJson(stdout, validatedUrl);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }
    }

    public string BuildDownloadArguments(MediaDownloadRequest request, string? ffmpegDirectory = null)
    {
        var list = BuildDownloadArgumentList(request, ffmpegDirectory);
        var sb = new StringBuilder();
        for (var i = 0; i < list.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            var arg = list[i];
            if (arg.Contains(' ', StringComparison.Ordinal) ||
                arg.Contains('+', StringComparison.Ordinal) ||
                arg.Contains('%', StringComparison.Ordinal) ||
                arg.Contains("://", StringComparison.Ordinal) ||
                arg.Contains('\\', StringComparison.Ordinal) ||
                arg.Contains(',', StringComparison.Ordinal))
            {
                sb.Append('"').Append(arg.Replace("\"", string.Empty, StringComparison.Ordinal)).Append('"');
            }
            else
            {
                sb.Append(arg);
            }
        }

        return sb.ToString();
    }

    private static List<string> BuildDownloadArgumentList(MediaDownloadRequest request, string? ffmpegDirectory)
    {
        ArgumentNullException.ThrowIfNull(request);
        var validatedUrl = ValidateHttpUrl(request.Url);

        var outputTemplate = Path.Combine(Path.GetFullPath(request.SaveDirectory), "%(title)s.%(ext)s");
        var args = new List<string>
        {
            "--newline",
            "--no-playlist"
        };

        if (!string.IsNullOrWhiteSpace(ffmpegDirectory))
        {
            args.Add("--ffmpeg-location");
            args.Add(Path.GetFullPath(ffmpegDirectory));
        }

        if (!string.IsNullOrWhiteSpace(request.AudioExtractFormat))
        {
            var fmt = request.AudioExtractFormat.Trim().ToUpperInvariant();
            if (!AllowedAudioFormats.Contains(fmt))
            {
                throw new ArgumentException($"Unsupported audio extract format '{request.AudioExtractFormat}'.", nameof(request));
            }

            args.Add("-x");
            args.Add("--audio-format");
            args.Add(fmt.ToLowerInvariant());
        }
        else if (!string.IsNullOrWhiteSpace(request.FormatId))
        {
            var rawFmt = request.FormatId.Trim();
            string formatExpr;
            if (string.Equals(rawFmt, "best", StringComparison.OrdinalIgnoreCase))
            {
                formatExpr = "bestvideo+bestaudio/best";
            }
            else if (string.Equals(rawFmt, "1080p", StringComparison.OrdinalIgnoreCase))
            {
                formatExpr = "bestvideo[height<=1080]+bestaudio/best[height<=1080]/best";
            }
            else if (string.Equals(rawFmt, "720p", StringComparison.OrdinalIgnoreCase))
            {
                formatExpr = "bestvideo[height<=720]+bestaudio/best[height<=720]/best";
            }
            else
            {
                var sanitizedFormat = SanitizeToken(rawFmt);
                if (string.IsNullOrWhiteSpace(sanitizedFormat))
                {
                    throw new ArgumentException("Invalid media format ID.", nameof(request));
                }

                formatExpr = $"{sanitizedFormat}+bestaudio/best";
            }

            args.Add("-f");
            args.Add(formatExpr);
            args.Add("--merge-output-format");
            args.Add("mkv");
        }
        else
        {
            args.Add("-f");
            args.Add("bestvideo+bestaudio/best");
            args.Add("--merge-output-format");
            args.Add("mkv");
        }

        if (request.EmbedSubtitles)
        {
            var langs = string.IsNullOrWhiteSpace(request.SubtitleLanguages)
                ? "en"
                : SanitizeToken(request.SubtitleLanguages);
            if (string.IsNullOrWhiteSpace(langs))
            {
                langs = "en";
            }

            args.Add("--write-subs");
            args.Add("--sub-langs");
            args.Add(langs);
            args.Add("--embed-subs");
        }

        args.Add("-o");
        args.Add(outputTemplate);
        args.Add("--");
        args.Add(validatedUrl);
        return args;
    }

    private static string ValidateHttpUrl(string url)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            !(string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException("Only absolute http/https media URLs are supported.", nameof(url));
        }

        return uri.AbsoluteUri;
    }

    private static string SanitizeToken(string value)
    {
        var cleaned = new string(value.Trim().Where(static c =>
            char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or ',' or '+').ToArray());
        return cleaned;
    }

    public async Task<DownloadItem> DownloadMediaAsync(
        MediaDownloadRequest request,
        IProgress<MediaProgressUpdate>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var validatedUrl = ValidateHttpUrl(request.Url);
        if (!IsYtDlpAvailable)
        {
            throw new FileNotFoundException($"yt-dlp.exe not found at '{_ytDlpPath}'.", _ytDlpPath);
        }

        Directory.CreateDirectory(request.SaveDirectory);

        var now = DateTimeOffset.UtcNow;
        var item = new DownloadItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Url = validatedUrl,
            OriginalUrl = validatedUrl,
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
        var argList = BuildDownloadArgumentList(request, ffmpegDir);

        string? tempCookieFile = null;
        var insertAt = Math.Max(0, argList.Count - 2); // Insert before "--" and URL
        if (!string.IsNullOrWhiteSpace(request.Referer))
        {
            argList.Insert(insertAt++, "--referer");
            argList.Insert(insertAt++, request.Referer.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.UserAgent))
        {
            argList.Insert(insertAt++, "--user-agent");
            argList.Insert(insertAt++, request.UserAgent.Trim());
        }

        if (!string.IsNullOrWhiteSpace(request.Cookies))
        {
            tempCookieFile = WriteTemporaryNetscapeCookieFile(validatedUrl, request.Cookies);
            if (!string.IsNullOrWhiteSpace(tempCookieFile))
            {
                argList.Insert(insertAt++, "--cookies");
                argList.Insert(insertAt++, tempCookieFile);
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _ytDlpPath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in argList)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };

        try
        {
            process.Start();
            // Drain stderr concurrently to prevent pipe buffer deadlocks on verbose warnings.
            var stderrTask = process.StandardError.ReadToEndAsync(ct);
            long lastDbPersistTick = 0;

            while (await process.StandardOutput.ReadLineAsync(ct).ConfigureAwait(false) is { } line)
            {
                ct.ThrowIfCancellationRequested();

                if (TryExtractDestinationPath(line, out var outputPath))
                {
                    item.FinalPath = outputPath;
                    item.Filename = Path.GetFileName(outputPath);
                }

                if (YtDlpParser.TryParseProgressLine(line, out var update) && update is not null)
                {
                    item.TotalBytes = update.TotalBytes ?? item.TotalBytes;
                    item.DownloadedBytes = update.DownloadedBytes ?? item.DownloadedBytes;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    progress?.Report(update);

                    var nowTick = Environment.TickCount64;
                    if (nowTick - lastDbPersistTick >= 750 || update.Percent >= 99.9)
                    {
                        lastDbPersistTick = nowTick;
                        await _downloadRepository.UpdateProgressAsync(item.Id, item.DownloadedBytes, DownloadStatus.Downloading, ct)
                            .ConfigureAwait(false);
                    }
                }
            }

            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var err = await stderrTask.ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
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
            TryKillProcessTree(process);
            item.Status = DownloadStatus.Canceled;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(tempCookieFile))
            {
                try
                {
                    File.Delete(tempCookieFile);
                }
                catch (IOException)
                {
                    // Best-effort cleanup of temp cookie jar.
                }
            }

            item.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
        }

        return item;
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process never started or already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Process already terminating.
        }
    }

    internal static string? WriteTemporaryNetscapeCookieFile(string url, string cookieHeader)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrWhiteSpace(cookieHeader))
        {
            return null;
        }

        var host = uri.Host;
        var domain = host.StartsWith('.') ? host : "." + host;
        var isSecure = string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ? "TRUE" : "FALSE";
        var sb = new StringBuilder();
        sb.AppendLine("# Netscape HTTP Cookie File");

        var count = 0;
        foreach (var pair in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = pair.IndexOf('=', StringComparison.Ordinal);
            if (eq <= 0)
            {
                continue;
            }

            var name = pair[..eq].Trim();
            var value = pair[(eq + 1)..].Trim();
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            sb.Append(domain).Append("\tTRUE\t/\t").Append(isSecure).Append("\t0\t")
                .Append(name).Append('\t').AppendLine(value);
            count++;
        }

        if (count == 0)
        {
            return null;
        }

        var path = Path.Combine(Path.GetTempPath(), $"jdi_cookies_{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static bool TryExtractDestinationPath(string line, out string path)
    {
        path = string.Empty;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        const string destPrefix = "[download] Destination:";
        if (line.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = line[destPrefix.Length..].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                path = candidate;
                return true;
            }
        }

        const string mergePrefix = "[Merger] Merging formats into ";
        if (line.StartsWith(mergePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = line[mergePrefix.Length..].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                path = candidate;
                return true;
            }
        }

        return false;
    }
}
