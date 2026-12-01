using System.IO;
using System.Text.Json;
using Microsoft.Win32;

namespace JustDownIt.Desktop.Services;

public interface INativeMessagingInstaller
{
    string BuildChromiumManifestJson(string nativeHostExePath, string extensionId);
    string BuildFirefoxManifestJson(string nativeHostExePath, string firefoxAddonId);
    IReadOnlyList<string> InstallAll(string chromeExtensionId, string firefoxAddonId = "justdownit@justdownit.local");
    void UninstallAll();
}

/// <summary>
/// Writes Native Messaging host manifests and registers HKCU browser keys
/// strictly upon explicit user request from Settings.
/// </summary>
public sealed class NativeMessagingInstaller : INativeMessagingInstaller
{
    public const string HostName = "com.justdownit.nativehost";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private static readonly string[] ChromiumRegistryPaths =
    [
        @"Software\Google\Chrome\NativeMessagingHosts\" + HostName,
        @"Software\Microsoft\Edge\NativeMessagingHosts\" + HostName,
        @"Software\BraveSoftware\Brave-Browser\NativeMessagingHosts\" + HostName,
        @"Software\CocCoc\Browser\NativeMessagingHosts\" + HostName,
        @"Software\Vivaldi\NativeMessagingHosts\" + HostName
    ];

    private const string FirefoxRegistryPath = @"Software\Mozilla\NativeMessagingHosts\" + HostName;

    public string BuildChromiumManifestJson(string nativeHostExePath, string extensionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(nativeHostExePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionId);

        var manifest = new
        {
            name = HostName,
            description = "JustDownIt Native Messaging Host",
            path = Path.GetFullPath(nativeHostExePath),
            type = "stdio",
            allowed_origins = new[]
            {
                $"chrome-extension://{extensionId.Trim()}/"
            }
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

    public IReadOnlyList<string> InstallAll(
        string chromeExtensionId,
        string firefoxAddonId = "justdownit@justdownit.local")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(chromeExtensionId);
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var baseDir = AppContext.BaseDirectory;
        var hostExePath = ResolveNativeHostExePath(baseDir);
        var chromiumManifestPath = Path.Combine(baseDir, $"{HostName}.chromium.json");
        var firefoxManifestPath = Path.Combine(baseDir, $"{HostName}.firefox.json");

        File.WriteAllText(chromiumManifestPath, BuildChromiumManifestJson(hostExePath, chromeExtensionId));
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
