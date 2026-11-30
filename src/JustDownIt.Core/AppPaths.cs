namespace JustDownIt.Core;

/// <summary>
/// Resolves portable-first paths relative to the executable directory by default.
/// </summary>
public static class AppPaths
{
    public static string GetBaseDirectory(string? baseDirectoryOverride = null) =>
        string.IsNullOrWhiteSpace(baseDirectoryOverride)
            ? AppContext.BaseDirectory
            : Path.GetFullPath(baseDirectoryOverride);

    public static string GetConfigFilePath(string? baseDirectoryOverride = null) =>
        Path.Combine(GetBaseDirectory(baseDirectoryOverride), "config.json");

    public static string GetDatabaseFilePath(string? baseDirectoryOverride = null) =>
        Path.Combine(GetBaseDirectory(baseDirectoryOverride), "justdownit.db");

    public static string GetBinDirectory(string? baseDirectoryOverride = null) =>
        Path.Combine(GetBaseDirectory(baseDirectoryOverride), "bin");

    public static string GetLogsDirectory(string? baseDirectoryOverride = null) =>
        Path.Combine(GetBaseDirectory(baseDirectoryOverride), "logs");

    public static string GetYtDlpPath(string? baseDirectoryOverride = null) =>
        Path.Combine(GetBinDirectory(baseDirectoryOverride), "yt-dlp.exe");

    public static string GetFfmpegPath(string? baseDirectoryOverride = null) =>
        Path.Combine(GetBinDirectory(baseDirectoryOverride), "ffmpeg.exe");
}
