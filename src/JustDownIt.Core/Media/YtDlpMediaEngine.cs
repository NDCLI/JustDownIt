using System.Diagnostics;
using System.Text;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Core.Text;

namespace JustDownIt.Core.Media;

public sealed class YtDlpMediaEngine : IMediaEngine
{
    private readonly IDownloadRepository _downloadRepository;
    private readonly IPostProcessor? _postProcessor;
    private readonly PortableSettings? _settings;
    private readonly string? _explicitYtDlpPath;
    private readonly string? _explicitFfmpegPath;

    public YtDlpMediaEngine(
        IDownloadRepository downloadRepository,
        string? ytDlpPath = null,
        string? ffmpegPath = null,
        IPostProcessor? postProcessor = null,
        PortableSettings? settings = null)
    {
        _downloadRepository = downloadRepository ?? throw new ArgumentNullException(nameof(downloadRepository));
        _explicitYtDlpPath = string.IsNullOrWhiteSpace(ytDlpPath) ? null : Path.GetFullPath(ytDlpPath);
        _explicitFfmpegPath = string.IsNullOrWhiteSpace(ffmpegPath) ? null : Path.GetFullPath(ffmpegPath);
        _postProcessor = postProcessor;
        _settings = settings;
    }

    public bool IsYtDlpAvailable => ResolveExecutablePath(_explicitYtDlpPath, "yt-dlp.exe", AppPaths.GetYtDlpPath()) is not null;
    public bool IsFfmpegAvailable => ResolveExecutablePath(_explicitFfmpegPath, "ffmpeg.exe", AppPaths.GetFfmpegPath()) is not null;

    internal string? ResolveYtDlpExecutable() =>
        ResolveExecutablePath(_explicitYtDlpPath, "yt-dlp.exe", AppPaths.GetYtDlpPath());

    internal string? ResolveFfmpegExecutable() =>
        ResolveExecutablePath(_explicitFfmpegPath, "ffmpeg.exe", AppPaths.GetFfmpegPath());

    private static string? ResolveExecutablePath(string? explicitPath, string exeFileName, string defaultAppPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return File.Exists(explicitPath) ? explicitPath : null;
        }

        if (File.Exists(defaultAppPath))
        {
            return defaultAppPath;
        }

        var installDir = AppPaths.GetInstallDirectory();
        var installBinCandidate = Path.Combine(installDir, "bin", exeFileName);
        if (File.Exists(installBinCandidate))
        {
            return installBinCandidate;
        }

        var installRootCandidate = Path.Combine(installDir, exeFileName);
        if (File.Exists(installRootCandidate))
        {
            return installRootCandidate;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    var candidate = Path.Combine(dir, exeFileName);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
                catch (ArgumentException)
                {
                    // Skip malformed PATH entries.
                }
            }
        }

        return null;
    }

    private static readonly HashSet<string> AllowedAudioFormats = new(StringComparer.OrdinalIgnoreCase)
    {
        "mp3", "flac", "m4a", "wav", "ogg", "opus", "aac"
    };

    public Task<MediaInfo> ProbeFormatsAsync(string url, CancellationToken ct = default) =>
        ProbeFormatsAsync(url, cookies: null, referer: null, userAgent: null, ct);

    public async Task<MediaInfo> ProbeFormatsAsync(
        string url,
        string? cookies,
        string? referer,
        string? userAgent,
        CancellationToken ct = default)
    {
        var validatedUrl = ValidateHttpUrl(url);
        var ytDlpExe = ResolveYtDlpExecutable();
        if (string.IsNullOrWhiteSpace(ytDlpExe))
        {
            var expectedPath = _explicitYtDlpPath ?? AppPaths.GetYtDlpPath();
            throw new FileNotFoundException($"yt-dlp.exe not found at '{expectedPath}'.", expectedPath);
        }

        var isYouTube = IsYouTubeUrl(validatedUrl);
        var attempts = new List<(bool UseCookies, string? YouTubeExtractorArgs)>();

        if (isYouTube)
        {
            // YouTube public videos work most reliably without raw browser cookies (which trigger PO-token/JS challenge format blocks);
            // fall back to alternate YouTube clients, then cookies if video is private/age-gated.
            attempts.Add((false, null));
            attempts.Add((false, "youtube:player_client=android_vr,tv_embedded,web"));
            if (!string.IsNullOrWhiteSpace(cookies))
            {
                attempts.Add((true, null));
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(cookies))
            {
                attempts.Add((true, null));
            }

            attempts.Add((false, null));
        }

        Exception? lastFailure = null;
        foreach (var (useCookies, ytArgs) in attempts)
        {
            var (exitCode, stdout, stderr) = await RunYtDlpProbeOnceAsync(
                ytDlpExe,
                validatedUrl,
                useCookies ? cookies : null,
                referer,
                userAgent,
                ytArgs,
                ct).ConfigureAwait(false);

            if (exitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
            {
                var info = YtDlpParser.ParseInfoJson(stdout, validatedUrl);
                if (info.Formats.Count > 0 || ReferenceEquals(ytArgs, attempts[^1].YouTubeExtractorArgs))
                {
                    return info;
                }

                // Got metadata with 0 formats -> try next strategy if available, keeping this as fallback.
                lastFailure = new InvalidOperationException("No downloadable formats found in this client profile.");
                continue;
            }

            var summary = ExtractCleanErrorMessage(stderr, exitCode);
            lastFailure = new InvalidOperationException($"yt-dlp probe failed: {summary}");
        }

        throw lastFailure ?? new InvalidOperationException("yt-dlp probe failed.");
    }

    private static ProcessStartInfo CreateYtDlpStartInfo(string ytDlpExe)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = ytDlpExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.Environment["PYTHONUTF8"] = "1";
        startInfo.Environment["PYTHONIOENCODING"] = "utf-8";
        // Some Windows launch contexts reject the Codex bin junction (WinError 448)
        // when yt-dlp searches the inherited PATH for helper programs.
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsWindows()
            && !string.IsNullOrEmpty(localAppData)
            && startInfo.Environment.TryGetValue("PATH", out var path)
            && !string.IsNullOrEmpty(path))
        {
            var codexBin = Path.Combine(localAppData, "Programs", "OpenAI", "Codex", "bin");
            var entries = path.Split(Path.PathSeparator);
            var filtered = entries.Where(entry => !string.Equals(
                Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'))
                    .Replace('/', '\\').TrimEnd('\\'),
                codexBin,
                StringComparison.OrdinalIgnoreCase)).ToArray();
            if (filtered.Length != entries.Length)
            {
                startInfo.Environment["PATH"] = string.Join(Path.PathSeparator, filtered);
            }
        }

        return startInfo;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunYtDlpProbeOnceAsync(
        string ytDlpExe,
        string validatedUrl,
        string? cookies,
        string? referer,
        string? userAgent,
        string? extractorArgs,
        CancellationToken ct)
    {
        var startInfo = CreateYtDlpStartInfo(ytDlpExe);
        startInfo.ArgumentList.Add("-J");
        startInfo.ArgumentList.Add("--encoding");
        startInfo.ArgumentList.Add("utf-8");
        startInfo.ArgumentList.Add("--no-playlist");
        startInfo.ArgumentList.Add("--skip-download");
        startInfo.ArgumentList.Add("--ignore-no-formats-error");
        startInfo.ArgumentList.Add("--no-warnings");

        if (!string.IsNullOrWhiteSpace(extractorArgs))
        {
            startInfo.ArgumentList.Add("--extractor-args");
            startInfo.ArgumentList.Add(extractorArgs);
        }

        if (!string.IsNullOrWhiteSpace(referer))
        {
            startInfo.ArgumentList.Add("--referer");
            startInfo.ArgumentList.Add(referer.Trim());
        }

        if (!string.IsNullOrWhiteSpace(userAgent))
        {
            startInfo.ArgumentList.Add("--user-agent");
            startInfo.ArgumentList.Add(userAgent.Trim());
        }

        string? tempCookieFile = null;
        if (!string.IsNullOrWhiteSpace(cookies))
        {
            tempCookieFile = WriteTemporaryNetscapeCookieFile(validatedUrl, cookies);
            if (!string.IsNullOrWhiteSpace(tempCookieFile))
            {
                startInfo.ArgumentList.Add("--cookies");
                startInfo.ArgumentList.Add(tempCookieFile);
            }
        }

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
            return (process.ExitCode, stdout, stderr);
        }
        catch (OperationCanceledException)
        {
            TryKillProcessTree(process);
            throw;
        }
        finally
        {
            TryDeleteTempFile(tempCookieFile);
        }
    }

    internal static bool IsYouTubeUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        var host = uri.Host.ToLowerInvariant();
        return host == "youtu.be" || host.EndsWith(".youtu.be", StringComparison.Ordinal) ||
               host == "youtube.com" || host.EndsWith(".youtube.com", StringComparison.Ordinal);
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

        var hasFfmpeg = !string.IsNullOrWhiteSpace(ffmpegDirectory);
        if (hasFfmpeg)
        {
            args.Add("--ffmpeg-location");
            args.Add(Path.GetFullPath(ffmpegDirectory!));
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
                formatExpr = hasFfmpeg ? "bestvideo+bestaudio/best" : "best[ext=mp4]/best";
            }
            else if (string.Equals(rawFmt, "1080p", StringComparison.OrdinalIgnoreCase))
            {
                formatExpr = hasFfmpeg
                    ? "bestvideo[height<=1080]+bestaudio/best[height<=1080]/best"
                    : "best[height<=1080][ext=mp4]/best[height<=1080]/best";
            }
            else if (string.Equals(rawFmt, "720p", StringComparison.OrdinalIgnoreCase))
            {
                formatExpr = hasFfmpeg
                    ? "bestvideo[height<=720]+bestaudio/best[height<=720]/best"
                    : "best[height<=720][ext=mp4]/best[height<=720]/best";
            }
            else
            {
                var sanitizedFormat = SanitizeToken(rawFmt);
                if (string.IsNullOrWhiteSpace(sanitizedFormat))
                {
                    throw new ArgumentException("Invalid media format ID.", nameof(request));
                }

                formatExpr = hasFfmpeg
                    ? $"{sanitizedFormat}+bestaudio/best"
                    : $"{sanitizedFormat}/best[ext=mp4]/best";
            }

            args.Add("-f");
            args.Add(formatExpr);
            if (hasFfmpeg)
            {
                args.Add("--merge-output-format");
                args.Add("mkv");
            }
        }
        else
        {
            args.Add("-f");
            args.Add(hasFfmpeg ? "bestvideo+bestaudio/best" : "best[ext=mp4]/best");
            if (hasFfmpeg)
            {
                args.Add("--merge-output-format");
                args.Add("mkv");
            }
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
        var ytDlpExe = ResolveYtDlpExecutable();
        if (string.IsNullOrWhiteSpace(ytDlpExe))
        {
            var expectedPath = _explicitYtDlpPath ?? AppPaths.GetYtDlpPath();
            throw new FileNotFoundException($"yt-dlp.exe not found at '{expectedPath}'.", expectedPath);
        }

        var ffmpegExe = ResolveFfmpegExecutable();
        var ffmpegDir = string.IsNullOrWhiteSpace(ffmpegExe) ? null : Path.GetDirectoryName(ffmpegExe);
        if (!string.IsNullOrWhiteSpace(request.AudioExtractFormat) && string.IsNullOrWhiteSpace(ffmpegDir))
        {
            throw new InvalidOperationException(
                $"Chuyển đổi âm thanh ({request.AudioExtractFormat}) cần có FFmpeg. Vui lòng cài FFmpeg trong Cài đặt > Công cụ Media hoặc nhấn nút Cài đặt công cụ.");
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
        await _downloadRepository.AppendLogAsync(
            item.Id,
            "Info",
            $"Starting yt-dlp media download ({(ffmpegDir is not null ? "FFmpeg enabled" : "progressive mode without FFmpeg")}): {validatedUrl}",
            ct).ConfigureAwait(false);

        var isYouTube = IsYouTubeUrl(validatedUrl);
        var downloadAttempts = new List<(bool UseCookies, string? ExtractorArgs, bool RelaxedFormat)>();
        if (isYouTube)
        {
            downloadAttempts.Add((false, null, false));
            downloadAttempts.Add((false, "youtube:player_client=android_vr,tv_embedded,web", true));
            if (!string.IsNullOrWhiteSpace(request.Cookies))
            {
                downloadAttempts.Add((true, null, true));
            }
        }
        else
        {
            if (!string.IsNullOrWhiteSpace(request.Cookies))
            {
                downloadAttempts.Add((true, null, false));
            }

            downloadAttempts.Add((false, null, false));
            downloadAttempts.Add((false, null, true));
        }

        try
        {
            var lastExitCode = -1;
            var lastErr = string.Empty;

            foreach (var (useCookies, extractorArgs, relaxedFormat) in downloadAttempts)
            {
                var attemptReq = relaxedFormat && string.IsNullOrWhiteSpace(request.AudioExtractFormat)
                    ? request with { FormatId = null }
                    : request;
                var argList = BuildDownloadArgumentList(attemptReq, ffmpegDir);

                if (relaxedFormat && string.IsNullOrWhiteSpace(request.AudioExtractFormat))
                {
                    var fIdx = argList.IndexOf("-f");
                    if (fIdx >= 0 && fIdx + 1 < argList.Count)
                    {
                        argList[fIdx + 1] = ffmpegDir is not null ? "bv*+ba/b" : "b[ext=mp4]/b";
                    }
                }

                string? tempCookieFile = null;
                var insertAt = Math.Max(0, argList.Count - 2); // Insert before "--" and URL
                if (!string.IsNullOrWhiteSpace(extractorArgs))
                {
                    argList.Insert(insertAt++, "--extractor-args");
                    argList.Insert(insertAt++, extractorArgs);
                }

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

                if (useCookies && !string.IsNullOrWhiteSpace(request.Cookies))
                {
                    tempCookieFile = WriteTemporaryNetscapeCookieFile(validatedUrl, request.Cookies);
                    if (!string.IsNullOrWhiteSpace(tempCookieFile))
                    {
                        argList.Insert(insertAt++, "--cookies");
                        argList.Insert(insertAt++, tempCookieFile);
                    }
                }

                var startInfo = CreateYtDlpStartInfo(ytDlpExe);
                startInfo.ArgumentList.Add("--encoding");
                startInfo.ArgumentList.Add("utf-8");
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
                            item.Filename = FilenameEncodingHelper.NormalizeFilename(Path.GetFileName(outputPath));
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
                    lastErr = await stderrTask.ConfigureAwait(false);
                    lastExitCode = process.ExitCode;

                    if (lastExitCode == 0)
                    {
                        break;
                    }
                }
                catch (OperationCanceledException)
                {
                    TryKillProcessTree(process);
                    throw;
                }
                finally
                {
                    TryDeleteTempFile(tempCookieFile);
                }
            }

            if (lastExitCode != 0)
            {
                item.Status = DownloadStatus.Failed;
                item.ErrorMessage = ExtractCleanErrorMessage(lastErr, lastExitCode);
                await _downloadRepository.AppendLogAsync(item.Id, "Error", item.ErrorMessage, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                if (_postProcessor is not null &&
                    _settings is not null &&
                    File.Exists(item.FinalPath) &&
                    (_settings.AutoConvertMedia ||
                     _settings.ScanWithWindowsDefender ||
                     _settings.CustomPostProcessRules.Any(static r => r.IsEnabled) ||
                     !string.IsNullOrWhiteSpace(_settings.AutoMoveCompletedDirectory)))
                {
                    item.Status = DownloadStatus.PostProcessing;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    await _downloadRepository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);

                    // Respect explicit AudioExtractFormat chosen in Multimedia Extractor; otherwise run Auto Convert.
                    var shouldAutoConvert = _settings.AutoConvertMedia && string.IsNullOrWhiteSpace(request.AudioExtractFormat);
                    var ppOptions = new PostProcessOptions(
                        AutoExtractArchives: false,
                        ScanWithWindowsDefender: _settings.ScanWithWindowsDefender,
                        AutoMoveDirectory: _settings.AutoMoveCompletedDirectory,
                        CompletionAction: PostCompletionAction.None,
                        AutoConvertMedia: shouldAutoConvert,
                        AutoConvertVideoFormat: _settings.AutoConvertVideoFormat,
                        AutoConvertAudioFormat: _settings.AutoConvertAudioFormat,
                        AutoConvertOverwriteOriginal: _settings.AutoConvertOverwriteOriginal,
                        CustomRules: _settings.CustomPostProcessRules);

                    var ppResult = await _postProcessor.ExecuteAsync(item, ppOptions, ct).ConfigureAwait(false);
                    if (ppResult.VirusScanClean == false)
                    {
                        item.Status = DownloadStatus.Failed;
                        item.ErrorMessage = ppResult.DiagnosticMessage ?? "Windows Defender flagged the downloaded media file.";
                        await _downloadRepository.AppendLogAsync(item.Id, "Error", item.ErrorMessage, CancellationToken.None).ConfigureAwait(false);
                        return item;
                    }

                    if (!string.IsNullOrWhiteSpace(ppResult.FinalPathAfterMove) &&
                        !string.Equals(ppResult.FinalPathAfterMove, item.FinalPath, StringComparison.OrdinalIgnoreCase))
                    {
                        item.FinalPath = ppResult.FinalPathAfterMove;
                        item.Filename = Path.GetFileName(ppResult.FinalPathAfterMove);
                    }

                    if (ppResult.Converted && !string.IsNullOrWhiteSpace(ppResult.ConvertedFilePath))
                    {
                        await _downloadRepository.AppendLogAsync(
                            item.Id,
                            "Info",
                            $"Auto-converted media ({(_settings.AutoConvertOverwriteOriginal ? "overwrite" : "copy")}): {ppResult.ConvertedFilePath}",
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    else if (shouldAutoConvert && !string.IsNullOrWhiteSpace(ppResult.DiagnosticMessage))
                    {
                        await _downloadRepository.AppendLogAsync(item.Id, "Warning", ppResult.DiagnosticMessage, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                }

                if (File.Exists(item.FinalPath))
                {
                    var actualLen = new FileInfo(item.FinalPath).Length;
                    if (actualLen > 0)
                    {
                        item.TotalBytes = actualLen;
                        item.DownloadedBytes = actualLen;
                    }
                }
                else if (item.TotalBytes > 0)
                {
                    item.DownloadedBytes = item.TotalBytes;
                }

                item.Status = DownloadStatus.Completed;
                item.CompletedAt = DateTimeOffset.UtcNow;
                await _downloadRepository.AppendLogAsync(item.Id, "Info", $"Media download completed: {item.FinalPath}", CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            item.Status = DownloadStatus.Canceled;
        }
        finally
        {
            item.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
        }

        return item;
    }

    private static void TryDeleteTempFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp cookie jar.
        }
    }

    internal static string ExtractCleanErrorMessage(string? stderr, int exitCode)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return $"yt-dlp exited with code {exitCode}.";
        }

        var lines = stderr
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var errorLines = lines
            .Where(static l => l.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase))
            .ToArray();

        if (errorLines.Length > 0)
        {
            var combined = string.Join(" | ", errorLines.Take(2));
            if (combined.Contains("facebook.com/login.php", StringComparison.OrdinalIgnoreCase))
            {
                return combined + " — Gợi ý: Facebook yêu cầu phiên đăng nhập cho Story/video riêng tư. Hãy bấm nút tải trực tiếp ở góc video bằng Extension JustDownIt để bắt luồng MP4 trực tiếp (fbcdn.net).";
            }

            return combined;
        }

        return lines.Length > 0
            ? lines[^1]
            : $"yt-dlp exited with code {exitCode}.";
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
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && host.Count(static c => c == '.') >= 2)
        {
            host = host[4..];
        }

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

            sb.Append(domain).Append("\tTRUE\t/\t").Append(isSecure).Append("\t2147483647\t")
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

        const string extractPrefix = "[ExtractAudio] Destination:";
        if (line.StartsWith(extractPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = line[extractPrefix.Length..].Trim().Trim('"');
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

        const string alreadySuffix = " has already been downloaded";
        if (line.StartsWith("[download] ", StringComparison.OrdinalIgnoreCase) &&
            line.EndsWith(alreadySuffix, StringComparison.OrdinalIgnoreCase))
        {
            var candidate = line["[download] ".Length..^alreadySuffix.Length].Trim().Trim('"');
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                path = candidate;
                return true;
            }
        }

        return false;
    }
}
