using System.Windows;
using System.Windows.Media;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Interop;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Services;

public sealed record AccentPreset(string Name, string Hex);

/// <summary>
/// Manages adaptive Light/Dark/System themes, accent palette presets, window backdrop modes,
/// typography scaling, and UI density tokens with graceful Windows 10 (19041+) fallback.
/// </summary>
public sealed class ThemeManagerService : IDisposable
{
    public static IReadOnlyList<AccentPreset> AccentPresets { get; } =
    [
        new("Royal Blue", "#2563EB"),
        new("Violet", "#7C3AED"),
        new("Indigo", "#4F46E5"),
        new("Emerald", "#10B981"),
        new("Teal", "#0D9488"),
        new("Amber", "#D97706"),
        new("Rose", "#E11D48"),
        new("Slate", "#64748B")
    ];

    private string _requestedTheme = "Dark";
    private string _requestedAccentHex = "#2563EB";
    private bool _useSystemAccent;
    private string _requestedBackdrop = "Auto";
    private string _requestedDensity = "Comfortable";
    private string _requestedTextSize = "Normal";
    private bool _systemHooked;

    public bool IsDarkTheme { get; private set; } = true;
    public string CurrentBackdrop { get; private set; } = "Auto";

    public event EventHandler? AppearanceChanged;

    public static bool ResolveIsDark(string? themeName, Func<bool>? readWindowsIsDark = null)
    {
        if (string.Equals(themeName, "Light", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(themeName, "System", StringComparison.OrdinalIgnoreCase))
        {
            return (readWindowsIsDark ?? ReadWindowsAppIsDark)();
        }

        return true;
    }

    public static bool ReadWindowsAppIsDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is not int value || value != 1;
        }
        catch
        {
            return true;
        }
    }

    public static double GetFontScale(string? textSize)
    {
        if (string.Equals(textSize, "Small", StringComparison.OrdinalIgnoreCase))
        {
            return 0.92;
        }

        if (string.Equals(textSize, "Large", StringComparison.OrdinalIgnoreCase))
        {
            return 1.12;
        }

        return 1.0;
    }

    public static double GetRowHeight(string? density)
    {
        if (string.Equals(density, "Compact", StringComparison.OrdinalIgnoreCase))
        {
            return 34.0;
        }

        if (string.Equals(density, "Spacious", StringComparison.OrdinalIgnoreCase))
        {
            return 54.0;
        }

        return 44.0;
    }

    public static Thickness GetCardPadding(string? density)
    {
        if (string.Equals(density, "Compact", StringComparison.OrdinalIgnoreCase))
        {
            return new Thickness(10, 8, 10, 8);
        }

        if (string.Equals(density, "Spacious", StringComparison.OrdinalIgnoreCase))
        {
            return new Thickness(18, 16, 18, 16);
        }

        return new Thickness(14, 12, 14, 12);
    }

    public static string GetEffectiveBackdropMode(string? requestedBackdrop, bool isWindows11)
    {
        if (!isWindows11)
        {
            return "None";
        }

        if (string.Equals(requestedBackdrop, "Acrylic", StringComparison.OrdinalIgnoreCase))
        {
            return "Acrylic";
        }

        if (string.Equals(requestedBackdrop, "None", StringComparison.OrdinalIgnoreCase))
        {
            return "None";
        }

        return "Mica";
    }

    public void ApplyTheme(string? themeName, string? accentHex)
    {
        ApplyAppearance(new PortableSettings
        {
            Theme = string.IsNullOrWhiteSpace(themeName) ? "Dark" : themeName,
            AccentColorHex = string.IsNullOrWhiteSpace(accentHex) ? "#2563EB" : accentHex,
            UseSystemAccent = _useSystemAccent,
            WindowBackdrop = _requestedBackdrop,
            UiDensity = _requestedDensity,
            TextSize = _requestedTextSize
        });
    }

    public void ApplyAppearance(PortableSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        _requestedTheme = string.IsNullOrWhiteSpace(settings.Theme) ? "Dark" : settings.Theme;
        _requestedAccentHex = string.IsNullOrWhiteSpace(settings.AccentColorHex) ? "#2563EB" : settings.AccentColorHex;
        _useSystemAccent = settings.UseSystemAccent;
        _requestedBackdrop = string.IsNullOrWhiteSpace(settings.WindowBackdrop) ? "Auto" : settings.WindowBackdrop;
        _requestedDensity = string.IsNullOrWhiteSpace(settings.UiDensity) ? "Comfortable" : settings.UiDensity;
        _requestedTextSize = string.IsNullOrWhiteSpace(settings.TextSize) ? "Normal" : settings.TextSize;

        UpdateSystemThemeHook();
        ApplyCore();
    }

    private void ApplyCore()
    {
        var isDark = ResolveIsDark(_requestedTheme);
        IsDarkTheme = isDark;
        CurrentBackdrop = GetEffectiveBackdropMode(_requestedBackdrop, Win32WindowHelper.IsWindows11);

        var app = Application.Current;
        if (app is null)
        {
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
            return;
        }

        var appTheme = isDark ? ApplicationTheme.Dark : ApplicationTheme.Light;
        var backdropType = Win32WindowHelper.ResolveBackdropType(_requestedBackdrop);
        ApplicationThemeManager.Apply(appTheme, backdropType, updateAccent: false);

        var accentColor = ResolveAccentColor(_useSystemAccent, _requestedAccentHex);
        if (_useSystemAccent)
        {
            ApplicationAccentColorManager.ApplySystemAccent();
        }
        else
        {
            ApplicationAccentColorManager.Apply(accentColor, appTheme, false, false);
        }

        ApplyDesignTokens(app.Resources, isDark, accentColor, _requestedDensity, _requestedTextSize, Win32WindowHelper.IsWindows11 && !string.Equals(CurrentBackdrop, "None", StringComparison.OrdinalIgnoreCase));

        foreach (Window win in app.Windows)
        {
            if (win is FluentWindow)
            {
                Win32WindowHelper.ApplyAdaptiveChrome(win, isDark, _requestedBackdrop);
            }
        }

        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }

    private static Color ResolveAccentColor(bool useSystemAccent, string accentHex)
    {
        if (useSystemAccent)
        {
            return SystemParameters.WindowGlassColor;
        }

        if (!string.IsNullOrWhiteSpace(accentHex))
        {
            try
            {
                if (ColorConverter.ConvertFromString(accentHex.Trim()) is Color parsed)
                {
                    return parsed;
                }
            }
            catch (FormatException)
            {
                // Fallback to Royal Blue.
            }
        }

        return Color.FromRgb(0x25, 0x63, 0xEB);
    }

    private static void ApplyDesignTokens(
        ResourceDictionary resources,
        bool isDark,
        Color accent,
        string density,
        string textSize,
        bool hasMaterialBackdrop)
    {
        if (isDark)
        {
            SetBrush(resources, "App.WindowBg", Color.FromArgb(hasMaterialBackdrop ? (byte)0xCC : (byte)0xFF, 0x0F, 0x13, 0x1A));
            SetBrush(resources, "App.SidebarBg", Color.FromArgb(hasMaterialBackdrop ? (byte)0xD6 : (byte)0xFF, 0x13, 0x18, 0x22));
            SetBrush(resources, "App.ToolbarBg", Color.FromArgb(hasMaterialBackdrop ? (byte)0xD8 : (byte)0xFF, 0x16, 0x1C, 0x27));
            SetBrush(resources, "App.CardBg", Color.FromArgb(0xFF, 0x18, 0x1F, 0x2B));
            SetBrush(resources, "App.CardBgHover", Color.FromArgb(0xFF, 0x1F, 0x28, 0x37));
            SetBrush(resources, "App.CardBorder", Color.FromArgb(0xFF, 0x2A, 0x33, 0x42));
            SetBrush(resources, "App.DividerBrush", Color.FromArgb(0xFF, 0x26, 0x2E, 0x3D));
            SetBrush(resources, "App.TextPrimary", Color.FromArgb(0xFF, 0xF3, 0xF6, 0xFC));
            SetBrush(resources, "App.TextSecondary", Color.FromArgb(0xFF, 0x9C, 0xA8, 0xBA));
            SetBrush(resources, "App.TextMuted", Color.FromArgb(0xFF, 0x6D, 0x79, 0x8C));
            SetBrush(resources, "App.GraphBg", Color.FromArgb(0xFF, 0x11, 0x16, 0x1F));
            SetBrush(resources, "App.RowAltBg", Color.FromArgb(0x30, 0x1C, 0x24, 0x33));
            SetBrush(resources, "App.BadgeBg", Color.FromArgb(0xFF, 0x23, 0x2C, 0x3C));
            SetBrush(resources, "App.WidgetBg", Color.FromArgb(0xEC, 0x14, 0x19, 0x23));
            SetBrush(resources, "App.WidgetBorder", Color.FromArgb(0xFF, 0x33, 0x41, 0x55));
        }
        else
        {
            SetBrush(resources, "App.WindowBg", Color.FromArgb(hasMaterialBackdrop ? (byte)0xD4 : (byte)0xFF, 0xF4, 0xF6, 0xFA));
            SetBrush(resources, "App.SidebarBg", Color.FromArgb(hasMaterialBackdrop ? (byte)0xDC : (byte)0xFF, 0xEB, 0xEF, 0xF5));
            SetBrush(resources, "App.ToolbarBg", Color.FromArgb(hasMaterialBackdrop ? (byte)0xE6 : (byte)0xFF, 0xFF, 0xFF, 0xFF));
            SetBrush(resources, "App.CardBg", Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF));
            SetBrush(resources, "App.CardBgHover", Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9));
            SetBrush(resources, "App.CardBorder", Color.FromArgb(0xFF, 0xD9, 0xE0, 0xEA));
            SetBrush(resources, "App.DividerBrush", Color.FromArgb(0xFF, 0xE2, 0xE8, 0xF0));
            SetBrush(resources, "App.TextPrimary", Color.FromArgb(0xFF, 0x11, 0x18, 0x27));
            SetBrush(resources, "App.TextSecondary", Color.FromArgb(0xFF, 0x4B, 0x55, 0x63));
            SetBrush(resources, "App.TextMuted", Color.FromArgb(0xFF, 0x6B, 0x72, 0x80));
            SetBrush(resources, "App.GraphBg", Color.FromArgb(0xFF, 0xF1, 0xF5, 0xF9));
            SetBrush(resources, "App.RowAltBg", Color.FromArgb(0x55, 0xE2, 0xE8, 0xF0));
            SetBrush(resources, "App.BadgeBg", Color.FromArgb(0xFF, 0xE5, 0xEA, 0xF2));
            SetBrush(resources, "App.WidgetBg", Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF));
            SetBrush(resources, "App.WidgetBorder", Color.FromArgb(0xFF, 0xCB, 0xD5, 0xE1));
        }

        SetBrush(resources, "App.AccentBrush", accent);
        SetBrush(resources, "App.AccentSubtleBrush", Color.FromArgb(isDark ? (byte)0x38 : (byte)0x24, accent.R, accent.G, accent.B));
        SetBrush(resources, "App.GraphStroke", accent);
        SetBrush(resources, "App.GraphFill", Color.FromArgb(isDark ? (byte)0x42 : (byte)0x2E, accent.R, accent.G, accent.B));
        SetBrush(resources, "App.SelectionBg", Color.FromArgb(isDark ? (byte)0x45 : (byte)0x2A, accent.R, accent.G, accent.B));

        var scale = GetFontScale(textSize);
        resources["App.FontSize.Xs"] = Math.Round(11.0 * scale, 1);
        resources["App.FontSize.Sm"] = Math.Round(12.0 * scale, 1);
        resources["App.FontSize.Body"] = Math.Round(13.0 * scale, 1);
        resources["App.FontSize.Subtitle"] = Math.Round(15.0 * scale, 1);
        resources["App.FontSize.Title"] = Math.Round(18.0 * scale, 1);

        resources["App.RowHeight"] = GetRowHeight(density);
        resources["App.CardPadding"] = GetCardPadding(density);
        resources["App.SectionGap"] = string.Equals(density, "Compact", StringComparison.OrdinalIgnoreCase)
            ? new Thickness(0, 0, 0, 8)
            : string.Equals(density, "Spacious", StringComparison.OrdinalIgnoreCase)
                ? new Thickness(0, 0, 0, 16)
                : new Thickness(0, 0, 0, 12);
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    private void UpdateSystemThemeHook()
    {
        var wantHook = string.Equals(_requestedTheme, "System", StringComparison.OrdinalIgnoreCase);
        if (wantHook && !_systemHooked)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _systemHooked = true;
        }
        else if (!wantHook && _systemHooked)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _systemHooked = false;
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General &&
            !string.Equals(_requestedTheme, "System", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (string.Equals(_requestedTheme, "System", StringComparison.OrdinalIgnoreCase))
            {
                ApplyCore();
            }
        });
    }

    public void Dispose()
    {
        if (_systemHooked)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            _systemHooked = false;
        }
    }
}
