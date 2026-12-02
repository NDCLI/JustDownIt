namespace JustDownIt.Core;

/// <summary>
/// Resolves portable-first paths relative to the executable directory when writable,
/// and automatically falls back to <c>%LOCALAPPDATA%\JustDownIt</c> when installed in a
/// read-only system directory such as <c>C:\Program Files\JustDownIt</c>.
/// </summary>
public static class AppPaths
{
    private static readonly Lazy<bool> IsInstallDirWritableLazy =
        new(() => IsDirectoryWritable(AppContext.BaseDirectory), LazyThreadSafetyMode.ExecutionAndPublication);

    public static bool IsPortableMode => IsInstallDirWritableLazy.Value;

    public static string GetInstallDirectory() => AppContext.BaseDirectory;

    public static string GetBaseDirectory(string? baseDirectoryOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(baseDirectoryOverride))
        {
            return Path.GetFullPath(baseDirectoryOverride);
        }

        if (IsInstallDirWritableLazy.Value)
        {
            return AppContext.BaseDirectory;
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localAppData))
        {
            localAppData = Path.GetTempPath();
        }

        var userDataDir = Path.Combine(localAppData, "JustDownIt");
        Directory.CreateDirectory(userDataDir);
        return userDataDir;
    }

    public static bool IsDirectoryWritable(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            var fullDir = Path.GetFullPath(directoryPath);
            if (!Directory.Exists(fullDir))
            {
                return false;
            }

            var probeFile = Path.Combine(fullDir, $".jdi_write_probe_{Guid.NewGuid():N}.tmp");
            using (File.Create(probeFile, bufferSize: 1, FileOptions.DeleteOnClose))
            {
                // Creation succeeded -> directory is writable by the current user.
            }

            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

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
