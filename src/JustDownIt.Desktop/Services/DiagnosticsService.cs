using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JustDownIt.Core;
using JustDownIt.Core.Models;
using Microsoft.Data.Sqlite;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace JustDownIt.Desktop.Services;

public sealed record DiagnosticCheckItem(string Name, string Status, string Detail);

public sealed record DiagnosticRepairReport(
    DateTimeOffset ExecutedAt,
    int PassedCount,
    int FixedCount,
    int WarningCount,
    IReadOnlyList<DiagnosticCheckItem> Items)
{
    public string ToDisplayText()
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"[{ExecutedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}] OK: {PassedCount} · Fixed: {FixedCount} · Warning: {WarningCount}");
        foreach (var item in Items)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"• [{item.Status}] {item.Name}: {item.Detail}");
        }

        return sb.ToString().TrimEnd();
    }
}

public interface IDiagnosticsService
{
    string LogsDirectory { get; }
    bool IsDetailedLoggingEnabled { get; }
    void SetDetailedLogging(bool enabled);
    string ReadRecentLogTail(int maxLines = 120);
    int ClearOldLogs();
    Task<DiagnosticRepairReport> RunQuickRepairAsync(PortableSettings settings, CancellationToken ct = default);
    Task<string> ExportDiagnosticBundleAsync(string outputZipPath, PortableSettings settings, CancellationToken ct = default);
    string BuildGitHubBugReportUrl(string? userDescription, string? recentLogExcerpt = null);
}

public sealed class DiagnosticsService : IDiagnosticsService
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly Regex SensitiveTokenRegex = new(
        @"(?i)(cookie|authorization|x-api-key|api[_-]?key|token|password|secret)(\s*[:=]\s*)([^\r\n;""']+)",
        RegexOptions.Compiled);

    private readonly string _baseDir;
    private readonly LoggingLevelSwitch? _levelSwitch;
    private readonly INativeMessagingInstaller? _nativeMessagingInstaller;

    public DiagnosticsService(
        LoggingLevelSwitch? levelSwitch = null,
        INativeMessagingInstaller? nativeMessagingInstaller = null,
        string? baseDirectoryOverride = null)
    {
        _baseDir = string.IsNullOrWhiteSpace(baseDirectoryOverride)
            ? AppPaths.GetBaseDirectory()
            : Path.GetFullPath(baseDirectoryOverride);
        _levelSwitch = levelSwitch;
        _nativeMessagingInstaller = nativeMessagingInstaller;
    }

    public string LogsDirectory => AppPaths.GetLogsDirectory(_baseDir);

    public bool IsDetailedLoggingEnabled =>
        _levelSwitch is not null && _levelSwitch.MinimumLevel <= LogEventLevel.Debug;

    public void SetDetailedLogging(bool enabled)
    {
        if (_levelSwitch is null)
        {
            return;
        }

        _levelSwitch.MinimumLevel = enabled ? LogEventLevel.Debug : LogEventLevel.Information;
        Log.Information(
            "Detailed activity logging switched to {Level}.",
            _levelSwitch.MinimumLevel);
    }

    public string ReadRecentLogTail(int maxLines = 120)
    {
        var clampedMax = Math.Clamp(maxLines, 10, 1000);
        if (!Directory.Exists(LogsDirectory))
        {
            return string.Empty;
        }

        var latestLog = Directory.EnumerateFiles(LogsDirectory, "justdownit-*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (string.IsNullOrWhiteSpace(latestLog) || !File.Exists(latestLog))
        {
            return string.Empty;
        }

        try
        {
            using var fs = new FileStream(latestLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs, Encoding.UTF8);
            var ring = new Queue<string>(clampedMax + 1);
            while (reader.ReadLine() is { } line)
            {
                if (ring.Count >= clampedMax)
                {
                    ring.Dequeue();
                }

                ring.Enqueue(line);
            }

            return string.Join(Environment.NewLine, ring);
        }
        catch (IOException ex)
        {
            return $"[Log read error: {ex.Message}]";
        }
    }

    public int ClearOldLogs()
    {
        if (!Directory.Exists(LogsDirectory))
        {
            return 0;
        }

        var files = Directory.EnumerateFiles(LogsDirectory, "justdownit-*.log")
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .ToArray();

        var deleted = 0;
        // Keep the newest active log file; delete older rotated files safely.
        for (var i = 1; i < files.Length; i++)
        {
            try
            {
                File.Delete(files[i]);
                deleted++;
            }
            catch (IOException)
            {
                // Skip locked file.
            }
            catch (UnauthorizedAccessException)
            {
                // Skip protected file.
            }
        }

        return deleted;
    }

    public async Task<DiagnosticRepairReport> RunQuickRepairAsync(PortableSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var items = new List<DiagnosticCheckItem>();

        // 1. Logs & bin directories
        try
        {
            var createdAny = false;
            if (!Directory.Exists(LogsDirectory))
            {
                Directory.CreateDirectory(LogsDirectory);
                createdAny = true;
            }

            var binDir = AppPaths.GetBinDirectory(_baseDir);
            if (!Directory.Exists(binDir))
            {
                Directory.CreateDirectory(binDir);
                createdAny = true;
            }

            items.Add(new DiagnosticCheckItem(
                "App Directories (logs/ & bin/)",
                createdAny ? "Fixed" : "OK",
                createdAny ? "Created missing application directories." : $"Writable at {_baseDir}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            items.Add(new DiagnosticCheckItem("App Directories", "Warning", ex.Message));
        }

        // 2. Default download directory
        try
        {
            var dlDir = settings.DefaultDownloadDirectory;
            if (string.IsNullOrWhiteSpace(dlDir))
            {
                items.Add(new DiagnosticCheckItem("Download Directory", "Warning", "Default download directory is empty."));
            }
            else if (!Directory.Exists(dlDir))
            {
                Directory.CreateDirectory(dlDir);
                items.Add(new DiagnosticCheckItem("Download Directory", "Fixed", $"Recreated missing folder: {dlDir}"));
            }
            else
            {
                items.Add(new DiagnosticCheckItem("Download Directory", "OK", dlDir));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            items.Add(new DiagnosticCheckItem("Download Directory", "Warning", ex.Message));
        }

        // 3. Clean stale temporary tool files in bin/
        try
        {
            var binDir = AppPaths.GetBinDirectory(_baseDir);
            var cleaned = 0;
            if (Directory.Exists(binDir))
            {
                foreach (var tmp in Directory.EnumerateFiles(binDir, "*.tmp"))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        File.Delete(tmp);
                        cleaned++;
                    }
                    catch (IOException)
                    {
                        // Ignore active temp files.
                    }
                }
            }

            items.Add(new DiagnosticCheckItem(
                "Temp Tool Cache Cleanup",
                cleaned > 0 ? "Fixed" : "OK",
                cleaned > 0 ? $"Removed {cleaned} stale temp file(s) from bin/." : "No stale temp files found."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            items.Add(new DiagnosticCheckItem("Temp Tool Cache Cleanup", "Warning", ex.Message));
        }

        // 4. SQLite Database integrity & WAL checkpoint
        var dbPath = AppPaths.GetDatabaseFilePath(_baseDir);
        if (File.Exists(dbPath))
        {
            try
            {
                await using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadWrite");
                await conn.OpenAsync(ct).ConfigureAwait(false);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE); PRAGMA quick_check;";
                var checkResult = Convert.ToString(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false), CultureInfo.InvariantCulture);
                var isOk = string.Equals(checkResult, "ok", StringComparison.OrdinalIgnoreCase);
                items.Add(new DiagnosticCheckItem(
                    "SQLite Database",
                    isOk ? "OK" : "Warning",
                    isOk ? "WAL checkpointed & integrity check passed (ok)." : $"Integrity check returned: {checkResult}"));
            }
            catch (Exception ex) when (ex is SqliteException or IOException)
            {
                items.Add(new DiagnosticCheckItem("SQLite Database", "Warning", ex.Message));
            }
        }
        else
        {
            items.Add(new DiagnosticCheckItem("SQLite Database", "Warning", $"Database not yet created at {dbPath}."));
        }

        // 5. Media tools availability
        var ytDlp = File.Exists(AppPaths.GetYtDlpPath(_baseDir));
        var ffmpeg = File.Exists(AppPaths.GetFfmpegPath(_baseDir));
        items.Add(new DiagnosticCheckItem(
            "Media Tools (yt-dlp & FFmpeg)",
            ytDlp && ffmpeg ? "OK" : "Warning",
            $"yt-dlp: {(ytDlp ? "Installed" : "Missing")} · FFmpeg: {(ffmpeg ? "Installed" : "Missing")}"));

        // 6. Browser Extension Native Messaging Host check/repair
        if (_nativeMessagingInstaller is not null)
        {
            try
            {
                var sync = _nativeMessagingInstaller.AutoDetectAndInstallAll();
                items.Add(new DiagnosticCheckItem(
                    "Browser Extension Bridge",
                    sync.RegisteredHostCount > 0 ? "Fixed" : "Warning",
                    sync.SummaryMessage));
            }
            catch (Exception ex)
            {
                items.Add(new DiagnosticCheckItem("Browser Extension Bridge", "Warning", ex.Message));
            }
        }

        var passed = items.Count(static i => i.Status == "OK");
        var fixedCount = items.Count(static i => i.Status == "Fixed");
        var warningCount = items.Count(static i => i.Status == "Warning");
        var report = new DiagnosticRepairReport(DateTimeOffset.UtcNow, passed, fixedCount, warningCount, items);
        Log.Information("Diagnostics & quick repair completed: OK={Ok}, Fixed={Fixed}, Warning={Warn}", passed, fixedCount, warningCount);
        return report;
    }

    public async Task<string> ExportDiagnosticBundleAsync(
        string outputZipPath,
        PortableSettings settings,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputZipPath);
        ArgumentNullException.ThrowIfNull(settings);

        var fullZipPath = Path.GetFullPath(outputZipPath);
        var parentDir = Path.GetDirectoryName(fullZipPath);
        if (!string.IsNullOrWhiteSpace(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var report = await RunQuickRepairAsync(settings, ct).ConfigureAwait(false);

        if (File.Exists(fullZipPath))
        {
            File.Delete(fullZipPath);
        }

        using var archive = ZipFile.Open(fullZipPath, ZipArchiveMode.Create);

        // 1. system-info.txt
        var sysInfo = BuildSystemInfoSummary(settings, report);
        await WriteTextEntryAsync(archive, "system-info.txt", sysInfo, ct).ConfigureAwait(false);

        // 2. config-sanitized.json (redacting all API keys & secrets)
        var sanitizedJson = SerializeSanitizedSettings(settings);
        await WriteTextEntryAsync(archive, "config-sanitized.json", sanitizedJson, ct).ConfigureAwait(false);

        // 3. Up to 3 newest sanitized log files
        if (Directory.Exists(LogsDirectory))
        {
            var logFiles = Directory.EnumerateFiles(LogsDirectory, "justdownit-*.log")
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .Take(3)
                .ToArray();

            foreach (var logFile in logFiles)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var fs = new FileStream(logFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var reader = new StreamReader(fs, Encoding.UTF8);
                    var rawContent = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                    var sanitizedLog = SanitizeLogText(rawContent);
                    await WriteTextEntryAsync(archive, $"logs/{Path.GetFileName(logFile)}", sanitizedLog, ct).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    // Skip unreadable log file.
                }
            }
        }

        return fullZipPath;
    }

    public string BuildGitHubBugReportUrl(string? userDescription, string? recentLogExcerpt = null)
    {
        var ver = GetAppVersionString();
        var title = string.IsNullOrWhiteSpace(userDescription)
            ? $"[Bug Report] JustDownIt v{ver}"
            : $"[Bug] {userDescription.Trim().Split('\n')[0].Trim()}";
        if (title.Length > 100)
        {
            title = title[..100];
        }

        var sb = new StringBuilder();
        sb.AppendLine("### Environment");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **App Version:** JustDownIt v{ver}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **OS:** {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Runtime:** {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"- **Detailed Logging:** {(IsDetailedLoggingEnabled ? "Enabled (Debug)" : "Standard (Info)")}");
        sb.AppendLine();
        sb.AppendLine("### Issue Description");
        sb.AppendLine(string.IsNullOrWhiteSpace(userDescription)
            ? "(Mô tả lỗi bạn gặp phải và các bước tái hiện...)"
            : userDescription.Trim());

        if (!string.IsNullOrWhiteSpace(recentLogExcerpt))
        {
            var sanitized = SanitizeLogText(recentLogExcerpt.Trim());
            if (sanitized.Length > 1100)
            {
                sanitized = sanitized[^1100..];
            }

            sb.AppendLine();
            sb.AppendLine("### Recent Log Excerpt");
            sb.AppendLine("```log");
            sb.AppendLine(sanitized);
            sb.AppendLine("```");
        }

        return $"https://github.com/longtygu/JustDownIt/issues/new?title={Uri.EscapeDataString(title)}&body={Uri.EscapeDataString(sb.ToString())}";
    }

    public static string SerializeSanitizedSettings(PortableSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var json = JsonSerializer.Serialize(settings, PrettyJsonOptions);
        using var doc = JsonDocument.Parse(json);
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Contains("Secret", StringComparison.OrdinalIgnoreCase) ||
                    prop.Name.Contains("Token", StringComparison.OrdinalIgnoreCase))
                {
                    var val = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() : null;
                    writer.WriteString(prop.Name, string.IsNullOrWhiteSpace(val) ? string.Empty : "***REDACTED***");
                }
                else
                {
                    prop.WriteTo(writer);
                }
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string SanitizeLogText(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
        {
            return string.Empty;
        }

        return SensitiveTokenRegex.Replace(rawText, "$1$2***REDACTED***");
    }

    private static string BuildSystemInfoSummary(PortableSettings settings, DiagnosticRepairReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"JustDownIt Diagnostic Bundle - Generated {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"App Version: v{GetAppVersionString()}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine(CultureInfo.InvariantCulture, $".NET Runtime: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"CPU Cores: {Environment.ProcessorCount}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Detailed Activity Log: {settings.EnableDetailedActivityLog}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Auto Convert Media: {settings.AutoConvertMedia} (video={settings.AutoConvertVideoFormat}, audio={settings.AutoConvertAudioFormat}, overwrite={settings.AutoConvertOverwriteOriginal})");
        sb.AppendLine();
        sb.AppendLine("=== Quick Diagnostics & Repair ===");
        sb.AppendLine(report.ToDisplayText());
        return sb.ToString();
    }

    private static string GetAppVersionString()
    {
        var v = typeof(DiagnosticsService).Assembly.GetName().Version;
        return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
    }

    private static async Task WriteTextEntryAsync(ZipArchive archive, string entryName, string content, CancellationToken ct)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
    }
}
