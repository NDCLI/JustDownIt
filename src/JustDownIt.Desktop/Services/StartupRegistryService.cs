using Microsoft.Win32;

namespace JustDownIt.Desktop.Services;

public interface IStartupRegistryService
{
    bool IsEnabled();
    void SetEnabled(bool enable, string executablePath);
}

/// <summary>
/// Manages optional HKCU Run startup registration ONLY when explicitly enabled by the user.
/// Preserves Portable-First Mode by never writing to the Registry automatically.
/// </summary>
public sealed class StartupRegistryService : IStartupRegistryService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string AppValueName = "JustDownIt";

    public bool IsEnabled()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
        return key?.GetValue(AppValueName) is string value && !string.IsNullOrWhiteSpace(value);
    }

    public void SetEnabled(bool enable, string executablePath)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        if (key is null)
        {
            return;
        }

        if (enable)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
            key.SetValue(AppValueName, $"\"{executablePath}\" --minimized", RegistryValueKind.String);
        }
        else
        {
            key.DeleteValue(AppValueName, throwOnMissingValue: false);
        }
    }
}
