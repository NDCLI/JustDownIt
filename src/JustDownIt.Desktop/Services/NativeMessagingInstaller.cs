using System.Diagnostics;
using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace JustDownIt.Desktop.Services;

public sealed record DetectedBrowserInfo(
    string Id,
    string Name,
    string ExecutablePath,
    string? UserDataDirectory,
    bool IsChromium,
    bool IsNativeHostRegistered,
    bool IsExtensionLoaded,
    string? DiscoveredExtensionId);

public sealed record BrowserAutoInstallResult(
    IReadOnlyList<DetectedBrowserInfo> Browsers,
    int RegisteredHostCount,
    string ExtensionDirectory,
    string EffectiveExtensionId,
    string SummaryMessage);

public interface INativeMessagingInstaller
{
    string BuildChromiumManifestJson(string nativeHostExePath, string extensionId);
    string BuildChromiumManifestJson(string nativeHostExePath, IEnumerable<string> extensionIds);
    string BuildFirefoxManifestJson(string nativeHostExePath, string firefoxAddonId);
    IReadOnlyList<string> InstallAll(string chromeExtensionId, string firefoxAddonId = "justdownit@justdownit.local");
    IReadOnlyList<DetectedBrowserInfo> DetectInstalledBrowsers();
    string EnsureExtensionDirectorySynchronized();
    BrowserAutoInstallResult AutoDetectAndInstallAll(string? customExtensionId = null, bool openBrowserExtensionPages = false);
    bool SyncExtensionAndHostOnStartup();
    void UninstallAll();
}

/// <summary>
/// Auto-detects installed Windows browsers (Chrome, Edge, Brave, CocCoc, Vivaldi, Opera, Firefox),
/// stages/synchronizes the bundled MV3 extension directory so it updates alongside app updates,
/// and registers HKCU Native Messaging Host manifests automatically using the deterministic Extension ID.
/// </summary>
public sealed class NativeMessagingInstaller : INativeMessagingInstaller
{
    public const string HostName = "com.justdownit.nativehost";
    public const string DefaultFirefoxAddonId = "justdownit@justdownit.local";
    public const string DefaultDeterministicExtensionId = "lomdfpfjmjbepcoifmjbanlmkdojcgjh";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private sealed record BrowserSpec(
        string Id,
        string Name,
        string ExeName,
        string NativeHostRegPath,
        bool IsChromium,
        string ExtensionsPageUrl,
        string[] CandidateExePaths,
        string? UserDataRelativeLocalAppData);

    private static readonly BrowserSpec[] KnownBrowsers =
    [
        new(
            "chrome",
            "Google Chrome",
            "chrome.exe",
            @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
            IsChromium: true,
            "chrome://extensions/",
            [
                @"Google\Chrome\Application\chrome.exe"
            ],
            @"Google\Chrome\User Data"),
        new(
            "edge",
            "Microsoft Edge",
            "msedge.exe",
            @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
            IsChromium: true,
            "edge://extensions/",
            [
                @"Microsoft\Edge\Application\msedge.exe"
            ],
            @"Microsoft\Edge\User Data"),
        new(
            "brave",
            "Brave",
            "brave.exe",
            @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + HostName,
            IsChromium: true,
            "brave://extensions/",
            [
                @"BraveSoftware\Brave-Browser\Application\brave.exe"
            ],
            @"BraveSoftware\Brave-Browser\User Data"),
        new(
            "coccoc",
            "Cốc Cốc",
            "browser.exe",
            @"Software\CocCoc\Browser\NativeMessagingHosts\" + HostName,
            IsChromium: true,
            "coccoc://extensions/",
            [
                @"CocCoc\Browser\Application\browser.exe"
            ],
            @"CocCoc\Browser\User Data"),
        new(
            "vivaldi",
            "Vivaldi",
            "vivaldi.exe",
            @"Software\Vivaldi\NativeMessagingHosts\" + HostName,
            IsChromium: true,
            "vivaldi://extensions/",
            [
                @"Vivaldi\Application\vivaldi.exe"
            ],
            @"Vivaldi\User Data"),
        new(
            "opera",
            "Opera",
            "opera.exe",
            @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
            IsChromium: true,
            "opera://extensions/",
            [
                @"Programs\Opera\opera.exe",
                @"Opera\opera.exe"
            ],
            null),
        new(
            "firefox",
            "Mozilla Firefox",
            "firefox.exe",
            @"Software\Mozilla\NativeMessagingHosts\" + HostName,
            IsChromium: false,
            "about:debugging#/runtime/this-firefox",
            [
                @"Mozilla Firefox\firefox.exe"
            ],
            null)
    ];

    private static readonly string[] ChromiumRegistryPaths =
    [
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + HostName,
        @"Software\CocCoc\Browser\NativeMessagingHosts\" + HostName,
        @"Software\Vivaldi\NativeMessagingHosts\" + HostName
    ];

    private const string FirefoxRegistryPath = @"Software\Mozilla\NativeMessagingHosts\" + HostName;

    public string BuildChromiumManifestJson(string nativeHostExePath, string extensionId) =>
        BuildChromiumManifestJson(nativeHostExePath, [extensionId]);

    public string BuildChromiumManifestJson(string nativeHostExePath, IEnumerable<string> extensionIds)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeHostExePath);
        ArgumentNullException.ThrowIfNull(extensionIds);

        var origins = extensionIds
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => $"chrome-extension://{id.Trim()}/")
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (origins.Length == 0)
        {
            origins = [$"chrome-extension://{DefaultDeterministicExtensionId}/"];
        }

        var manifest = new
        {
            name = HostName,
            description = "JustDownIt Native Messaging Host",
            path = Path.GetFullPath(nativeHostExePath),
            type = "stdio",
            allowed_origins = origins
        };

        return JsonSerializer.Serialize(manifest, JsonOptions);
    }

    public string BuildFirefoxManifestJson(string nativeHostExePath, string firefoxAddonId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeHostExePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(firefoxAddonId);

        var manifest = new
        {
            name = HostName,
            description = "JustDownIt Native Messaging Host",
            path = Path.GetFullPath(nativeHostExePath),
            type = "stdio",
            allowed_extensions = new[]
            {
                firefoxAddonId.Trim()
            }
        };

        return JsonSerializer.Serialize(manifest, JsonOptions);
    }

    public IReadOnlyList<DetectedBrowserInfo> DetectInstalledBrowsers()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var detected = new List<DetectedBrowserInfo>();
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        foreach (var spec in KnownBrowsers)
        {
            var exePath = FindBrowserExecutable(spec, pf, pf86, localAppData);
            if (string.IsNullOrWhiteSpace(exePath))
            {
                continue;
            }

            string? userDataDir = null;
            if (!string.IsNullOrWhiteSpace(spec.UserDataRelativeLocalAppData) && !string.IsNullOrWhiteSpace(localAppData))
            {
                var candidate = Path.Combine(localAppData, spec.UserDataRelativeLocalAppData);
                if (Directory.Exists(candidate))
                {
                    userDataDir = candidate;
                }
            }

            var isHostRegistered = IsNativeHostRegistered(spec.NativeHostRegPath);
            var discoveredId = spec.IsChromium && !string.IsNullOrWhiteSpace(userDataDir)
                ? TryDiscoverExtensionIdInUserData(userDataDir)
                : null;

            detected.Add(new DetectedBrowserInfo(
                Id: spec.Id,
                Name: spec.Name,
                ExecutablePath: exePath,
                UserDataDirectory: userDataDir,
                IsChromium: spec.IsChromium,
                IsNativeHostRegistered: isHostRegistered,
                IsExtensionLoaded: !string.IsNullOrWhiteSpace(discoveredId),
                DiscoveredExtensionId: discoveredId));
        }

        return detected;
    }

    public string EnsureExtensionDirectorySynchronized()
    {
        var installDir = AppContext.BaseDirectory;
        var writableDataDir = JustDownIt.Core.AppPaths.GetBaseDirectory();
        var stagedDir = Path.Combine(writableDataDir, "extension");
        var sourceDir = ResolveSourceExtensionDirectory(installDir);

        if (!string.IsNullOrWhiteSpace(sourceDir) &&
            !string.Equals(Path.GetFullPath(sourceDir).TrimEnd('\\'), Path.GetFullPath(stagedDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
        {
            CopyDirectoryRecursive(sourceDir, stagedDir);
        }
        else
        {
            Directory.CreateDirectory(stagedDir);
        }

        return stagedDir;
    }

    public BrowserAutoInstallResult AutoDetectAndInstallAll(
        string? customExtensionId = null,
        bool openBrowserExtensionPages = false)
    {
        var extDir = EnsureExtensionDirectorySynchronized();
        var browsers = DetectInstalledBrowsers();

        var idsToAuthorize = new List<string> { DefaultDeterministicExtensionId };
        if (!string.IsNullOrWhiteSpace(customExtensionId))
        {
            idsToAuthorize.Add(customExtensionId.Trim());
        }

        foreach (var browser in browsers)
        {
            if (!string.IsNullOrWhiteSpace(browser.DiscoveredExtensionId))
            {
                idsToAuthorize.Add(browser.DiscoveredExtensionId);
            }
        }

        var registered = InstallWithOrigins(idsToAuthorize, DefaultFirefoxAddonId);
        var updatedBrowsers = DetectInstalledBrowsers();

        if (openBrowserExtensionPages && OperatingSystem.IsWindows())
        {
            var openedAny = false;
            foreach (var b in updatedBrowsers.Where(static x => x.IsChromium && !x.IsExtensionLoaded))
            {
                var spec = KnownBrowsers.FirstOrDefault(s => string.Equals(s.Id, b.Id, StringComparison.OrdinalIgnoreCase));
                if (spec is null)
                {
                    continue;
                }

                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = b.ExecutablePath,
                        Arguments = spec.ExtensionsPageUrl,
                        UseShellExecute = true
                    });
                    openedAny = true;
                    break; // Open primary unloaded browser cleanly without spamming 5 browser windows.
                }
                catch
                {
                    // Ignore browser launch errors.
                }
            }

            if (openedAny && Directory.Exists(extDir))
            {
                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"\"{extDir}\"") { UseShellExecute = true });
                }
                catch
                {
                    // Ignore Explorer launch errors.
                }
            }
        }

        var loadedCount = updatedBrowsers.Count(static b => b.IsExtensionLoaded);
        var browserNames = updatedBrowsers.Count > 0
            ? string.Join(", ", updatedBrowsers.Select(static b => b.Name))
            : "None";

        var summary = updatedBrowsers.Count == 0
            ? $"Registered NativeHost ({registered.Count} keys). Extension staged at {extDir}."
            : $"Detected {updatedBrowsers.Count} browser(s): {browserNames}. NativeHost registered ({registered.Count} keys), {loadedCount} extension(s) already active.";

        return new BrowserAutoInstallResult(
            Browsers: updatedBrowsers,
            RegisteredHostCount: registered.Count,
            ExtensionDirectory: extDir,
            EffectiveExtensionId: DefaultDeterministicExtensionId,
            SummaryMessage: summary);
    }

    public bool SyncExtensionAndHostOnStartup()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var extDir = EnsureExtensionDirectorySynchronized();
            var anyRegistered = ChromiumRegistryPaths.Any(IsNativeHostRegistered) || IsNativeHostRegistered(FirefoxRegistryPath);
            var browsers = DetectInstalledBrowsers();
            var anyLoaded = browsers.Any(static b => b.IsExtensionLoaded);

            if (!anyRegistered && !anyLoaded)
            {
                return false;
            }

            var ids = new List<string> { DefaultDeterministicExtensionId };
            foreach (var b in browsers)
            {
                if (!string.IsNullOrWhiteSpace(b.DiscoveredExtensionId))
                {
                    ids.Add(b.DiscoveredExtensionId);
                }
            }

            _ = InstallWithOrigins(ids, DefaultFirefoxAddonId);
            return Directory.Exists(extDir);
        }
        catch
        {
            return false;
        }
    }

    public IReadOnlyList<string> InstallAll(
        string chromeExtensionId,
        string firefoxAddonId = DefaultFirefoxAddonId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chromeExtensionId);
        return InstallWithOrigins([DefaultDeterministicExtensionId, chromeExtensionId.Trim()], firefoxAddonId);
    }

    private List<string> InstallWithOrigins(
        IEnumerable<string> chromeExtensionIds,
        string firefoxAddonId)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var installDir = AppContext.BaseDirectory;
        var writableDataDir = JustDownIt.Core.AppPaths.GetBaseDirectory();
        Directory.CreateDirectory(writableDataDir);
        var hostExePath = ResolveNativeHostExePath(installDir);
        var chromiumManifestPath = Path.Combine(writableDataDir, $"{HostName}.chromium.json");
        var firefoxManifestPath = Path.Combine(writableDataDir, $"{HostName}.firefox.json");

        File.WriteAllText(chromiumManifestPath, BuildChromiumManifestJson(hostExePath, chromeExtensionIds));
        File.WriteAllText(firefoxManifestPath, BuildFirefoxManifestJson(hostExePath, firefoxAddonId));

        var registered = new List<string>();
        foreach (var regPath in ChromiumRegistryPaths)
        {
            using var key = Registry.CurrentUser.CreateSubKey(regPath);
            key?.SetValue(null, chromiumManifestPath, RegistryValueKind.String);
            registered.Add(regPath);
        }

        using (var ffKey = Registry.CurrentUser.CreateSubKey(FirefoxRegistryPath))
        {
            ffKey?.SetValue(null, firefoxManifestPath, RegistryValueKind.String);
            registered.Add(FirefoxRegistryPath);
        }

        return registered;
    }

    internal static string? TryDiscoverExtensionIdInUserData(string userDataDir)
    {
        if (string.IsNullOrWhiteSpace(userDataDir) || !Directory.Exists(userDataDir))
        {
            return null;
        }

        var profileDirs = new List<string>();
        var defaultDir = Path.Combine(userDataDir, "Default");
        if (Directory.Exists(defaultDir))
        {
            profileDirs.Add(defaultDir);
        }

        try
        {
            foreach (var dir in Directory.GetDirectories(userDataDir, "Profile *"))
            {
                profileDirs.Add(dir);
            }
        }
        catch
        {
            // Ignore restricted directories.
        }

        foreach (var profile in profileDirs)
        {
            foreach (var prefName in new[] { "Secure Preferences", "Preferences" })
            {
                var prefPath = Path.Combine(profile, prefName);
                if (!File.Exists(prefPath))
                {
                    continue;
                }

                try
                {
                    var fi = new FileInfo(prefPath);
                    if (fi.Length <= 0 || fi.Length > 16 * 1024 * 1024)
                    {
                        continue;
                    }

                    using var stream = new FileStream(prefPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var doc = JsonDocument.Parse(stream);
                    var found = FindJustDownItExtensionIdInPreferencesJson(doc.RootElement);
                    if (!string.IsNullOrWhiteSpace(found))
                    {
                        return found;
                    }
                }
                catch
                {
                    // Ignore locked or malformed profile JSON.
                }
            }
        }

        return null;
    }

    internal static string? FindJustDownItExtensionIdInPreferencesJson(JsonElement root)
    {
        if (!root.TryGetProperty("extensions", out var extRoot) ||
            !extRoot.TryGetProperty("settings", out var settings) ||
            settings.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var prop in settings.EnumerateObject())
        {
            var id = prop.Name;
            if (string.Equals(id, DefaultDeterministicExtensionId, StringComparison.OrdinalIgnoreCase))
            {
                return id;
            }

            if (prop.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (prop.Value.TryGetProperty("path", out var pathProp))
            {
                var pathVal = pathProp.GetString() ?? string.Empty;
                if (pathVal.Contains("JustDownIt", StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }

            if (prop.Value.TryGetProperty("manifest", out var manifestProp) &&
                manifestProp.ValueKind == JsonValueKind.Object &&
                manifestProp.TryGetProperty("name", out var nameProp))
            {
                var nameVal = nameProp.GetString() ?? string.Empty;
                if (nameVal.Contains("JustDownIt", StringComparison.OrdinalIgnoreCase))
                {
                    return id;
                }
            }
        }

        return null;
    }

    private static string? FindBrowserExecutable(BrowserSpec spec, string pf, string pf86, string localAppData)
    {
        if (OperatingSystem.IsWindows())
        {
            foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                try
                {
                    using var key = root.OpenSubKey($@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\{spec.ExeName}");
                    var raw = key?.GetValue(null) as string;
                    if (!string.IsNullOrWhiteSpace(raw))
                    {
                        var cleaned = raw.Trim().Trim('"');
                        if (File.Exists(cleaned) &&
                            (!string.Equals(spec.Id, "coccoc", StringComparison.OrdinalIgnoreCase) ||
                             cleaned.Contains("CocCoc", StringComparison.OrdinalIgnoreCase)))
                        {
                            return cleaned;
                        }
                    }
                }
                catch
                {
                    // Ignore inaccessible registry keys.
                }
            }
        }

        foreach (var rootDir in new[] { pf, pf86, localAppData })
        {
            if (string.IsNullOrWhiteSpace(rootDir))
            {
                continue;
            }

            foreach (var rel in spec.CandidateExePaths)
            {
                var candidate = Path.Combine(rootDir, rel);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool IsNativeHostRegistered(string regPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(regPath);
            var manifestPath = key?.GetValue(null) as string;
            return !string.IsNullOrWhiteSpace(manifestPath) && File.Exists(manifestPath);
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveSourceExtensionDirectory(string baseDir)
    {
        var adjacent = Path.Combine(baseDir, "extension");
        var current = new DirectoryInfo(baseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        for (var depth = 0; depth < 6 && current is not null; depth++)
        {
            var directCandidate = Path.Combine(current.FullName, "JustDownIt.BrowserExtension");
            if (File.Exists(Path.Combine(directCandidate, "manifest.json")))
            {
                return directCandidate;
            }

            var srcCandidate = Path.Combine(current.FullName, "src", "JustDownIt.BrowserExtension");
            if (File.Exists(Path.Combine(srcCandidate, "manifest.json")))
            {
                return srcCandidate;
            }

            current = current.Parent;
        }

        return File.Exists(Path.Combine(adjacent, "manifest.json")) ? adjacent : null;
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            var destFile = Path.Combine(destDir, Path.GetFileName(file));
            try
            {
                var srcInfo = new FileInfo(file);
                if (File.Exists(destFile))
                {
                    var dstInfo = new FileInfo(destFile);
                    if (dstInfo.Length == srcInfo.Length &&
                        dstInfo.LastWriteTimeUtc == srcInfo.LastWriteTimeUtc)
                    {
                        continue;
                    }
                }

                File.Copy(file, destFile, overwrite: true);
            }
            catch (IOException)
            {
                // Skip transiently locked files (e.g. browser reading extension assets).
            }
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            var destSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
            CopyDirectoryRecursive(subDir, destSubDir);
        }
    }

    private static string ResolveNativeHostExePath(string baseDir)
    {
        var adjacent = Path.Combine(baseDir, "JustDownIt.NativeHost.exe");
        if (File.Exists(adjacent))
        {
            return adjacent;
        }

        var parentConfigDir = Directory.GetParent(baseDir)?.Parent?.Parent?.FullName;
        if (!string.IsNullOrWhiteSpace(parentConfigDir))
        {
            foreach (var config in new[] { "Release", "Debug" })
            {
                var devCandidate = Path.GetFullPath(Path.Combine(
                    parentConfigDir,
                    "..",
                    "JustDownIt.NativeHost",
                    "bin",
                    config,
                    "net8.0",
                    "JustDownIt.NativeHost.exe"));
                if (File.Exists(devCandidate))
                {
                    return devCandidate;
                }
            }
        }

        throw new FileNotFoundException(
            $"Could not locate JustDownIt.NativeHost.exe alongside {baseDir}. Rebuild the solution cleanly.",
            adjacent);
    }

    public void UninstallAll()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        foreach (var regPath in ChromiumRegistryPaths)
        {
            Registry.CurrentUser.DeleteSubKeyTree(regPath, throwOnMissingSubKey: false);
        }

        Registry.CurrentUser.DeleteSubKeyTree(FirefoxRegistryPath, throwOnMissingSubKey: false);
    }
}
