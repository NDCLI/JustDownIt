using System.Windows.Media;
using JustDownIt.Desktop.Interop;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Services;

public sealed class ThemeManagerService
{
    public bool IsDarkTheme { get; private set; } = true;

    public void ApplyTheme(string? themeName, string? accentHex)
    {
        var isDark = !string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase);
        IsDarkTheme = isDark;

        if (System.Windows.Application.Current is null)
        {
            return;
        }

        var appTheme = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        var backdrop = Win32WindowHelper.IsWindows11 ? WindowBackdropType.Mica : WindowBackdropType.None;

        ApplicationThemeManager.Apply(appTheme, backdrop, updateAccent: false);

        if (!string.IsNullOrWhiteSpace(accentHex))
        {
            try
            {
                if (ColorConverter.ConvertFromString(accentHex) is Color accentColor)
                {
                    ApplicationAccentColorManager.Apply(
                        accentColor,
                        appTheme,
                        false,
                        false);
                    return;
                }
            }
            catch (FormatException)
            {
                // Fallback to system accent below.
            }
        }

        ApplicationAccentColorManager.ApplySystemAccent();
    }
}
