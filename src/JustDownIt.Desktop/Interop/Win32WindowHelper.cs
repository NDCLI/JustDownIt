using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Interop;

/// <summary>
/// Provides adaptive Windows 10 (19041+) and Windows 11 (22000+) DWM chrome,
/// backdrop degradation, and tool-window extended styles without throwing on older builds.
/// </summary>
public static partial class Win32WindowHelper
{
    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeLegacy = 19;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private const int GwlExStyle = -20;
    private const nint WsExToolWindow = 0x00000080;
    private const nint WsExNoActivate = 0x08000000;

    public static bool IsWindows11 => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);

    public static WindowBackdropType ResolveBackdropType(string? backdropMode)
    {
        if (!IsWindows11)
        {
            return WindowBackdropType.None;
        }

        return backdropMode?.Trim() switch
        {
            var m when string.Equals(m, "Acrylic", StringComparison.OrdinalIgnoreCase) => WindowBackdropType.Acrylic,
            var m when string.Equals(m, "None", StringComparison.OrdinalIgnoreCase) => WindowBackdropType.None,
            _ => WindowBackdropType.Mica
        };
    }

    public static void ApplyAdaptiveChrome(Window window, bool isDark) =>
        ApplyAdaptiveChrome(window, isDark, "Auto");

    public static void ApplyAdaptiveChrome(Window window, bool isDark, string? backdropMode)
    {
        ArgumentNullException.ThrowIfNull(window);

        if (window is FluentWindow fluentWindow)
        {
            var resolvedBackdrop = ResolveBackdropType(backdropMode);
            fluentWindow.WindowBackdropType = resolvedBackdrop;

            if (!IsWindows11 || resolvedBackdrop == WindowBackdropType.None)
            {
                fluentWindow.BorderThickness = new Thickness(1);
                fluentWindow.BorderBrush = new SolidColorBrush(isDark
                    ? Color.FromRgb(48, 54, 66)
                    : Color.FromRgb(209, 213, 219));
            }
            else
            {
                fluentWindow.BorderThickness = new Thickness(0);
            }
        }

        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero)
        {
            return;
        }

        ApplyDarkTitlebar(hwnd, isDark);

        if (IsWindows11)
        {
            ApplyRoundedCorners(hwnd);
        }
    }

    public static void ApplyToolWindowNoActivate(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == nint.Zero)
        {
            return;
        }

        ApplyToolWindowNoActivate(hwnd);
    }

    public static void ApplyToolWindowNoActivate(nint hwnd)
    {
        if (hwnd == nint.Zero || !OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var currentStyle = GetWindowLongPtrCompat(hwnd);
            var desired = currentStyle | WsExToolWindow | WsExNoActivate;
            _ = SetWindowLongPtrCompat(hwnd, desired);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            // Ignore safely on non-standard hosts.
        }
    }

    private static unsafe void ApplyDarkTitlebar(nint hwnd, bool isDark)
    {
        try
        {
            var value = isDark ? 1 : 0;
            var hr = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, &value, sizeof(int));
            if (hr != 0)
            {
                _ = DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeLegacy, &value, sizeof(int));
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            // Graceful fallback on builds without DWM attribute support.
        }
    }

    private static unsafe void ApplyRoundedCorners(nint hwnd)
    {
        try
        {
            var preference = DwmwcpRound;
            _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, &preference, sizeof(int));
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            // Ignore safely on Windows 10.
        }
    }

    private static nint GetWindowLongPtrCompat(nint hwnd) =>
        nint.Size == 8 ? GetWindowLongPtr64(hwnd, GwlExStyle) : GetWindowLong32(hwnd, GwlExStyle);

    private static nint SetWindowLongPtrCompat(nint hwnd, nint newStyle) =>
        nint.Size == 8 ? SetWindowLongPtr64(hwnd, GwlExStyle, newStyle) : SetWindowLong32(hwnd, GwlExStyle, newStyle);

    [LibraryImport("dwmapi.dll")]
    private static unsafe partial int DwmSetWindowAttribute(
        nint hwnd,
        int dwAttribute,
        void* pvAttribute,
        int cbAttribute);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static partial nint GetWindowLongPtr64(nint hwnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static partial nint GetWindowLong32(nint hwnd, int nIndex);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static partial nint SetWindowLongPtr64(nint hwnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static partial nint SetWindowLong32(nint hwnd, int nIndex, nint dwNewLong);
}
