using System.Windows;
using System.Windows.Media;

namespace JustDownIt.Desktop.Services;

public sealed record ThemePresetDefinition(
    string Id,
    string DisplayName,
    string Description,
    string RecommendedMode,
    string DarkSurfaceHex,
    string DarkPanelHex,
    string DarkCardHex,
    string DarkCardInnerHex,
    string LightSurfaceHex,
    string LightPanelHex,
    string LightCardHex,
    string LightCardInnerHex,
    string AccentHex,
    string ProgressHex,
    double CardCornerRadius,
    double ButtonCornerRadius,
    string RecommendedBackdrop);

public sealed record AppearancePalette(
    Color WindowSurface,
    Color Panel,
    Color Card,
    Color CardInner,
    Color CardBorder,
    Color Accent,
    Color ProgressFill = default)
{
    public Color EffectiveProgressFill => ProgressFill.A == 0 ? Accent : ProgressFill;
}

/// <summary>
/// Builds cohesive Light/Dark surface, panel, card, border, accent, and progress colors
/// supporting curated theme presets (inspired by MDM's multi-theme system), window transparency,
/// card opacity, custom color overrides, and accent tint blending.
/// </summary>
public static class AppearancePaletteBuilder
{
    public static IReadOnlyList<ThemePresetDefinition> BuiltInPresets { get; } =
    [
        new(
            Id: "Default",
            DisplayName: "Fluent Default",
            Description: "Windows 11 balanced slate & Royal Blue",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#1B1D22",
            DarkPanelHex: "#22252C",
            DarkCardHex: "#2A2D35",
            DarkCardInnerHex: "#33373F",
            LightSurfaceHex: "#F3F4F7",
            LightPanelHex: "#FAFAFC",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#F2F4F8",
            AccentHex: "#2563EB",
            ProgressHex: "#38BDF8",
            CardCornerRadius: 10,
            ButtonCornerRadius: 8,
            RecommendedBackdrop: "None"),
        new(
            Id: "Emerald",
            DisplayName: "Emerald",
            Description: "Deep charcoal with vivid emerald accents",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#181A19",
            DarkPanelHex: "#1E2220",
            DarkCardHex: "#242A27",
            DarkCardInnerHex: "#2C3430",
            LightSurfaceHex: "#F4F8F6",
            LightPanelHex: "#FAFDFB",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#EAF5EF",
            AccentHex: "#17A673",
            ProgressHex: "#3ECF8E",
            CardCornerRadius: 8,
            ButtonCornerRadius: 6,
            RecommendedBackdrop: "None"),
        new(
            Id: "Aero",
            DisplayName: "Aero Glass",
            Description: "Classic cool glass with glossy green progress",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#1B222B",
            DarkPanelHex: "#222B36",
            DarkCardHex: "#283341",
            DarkCardInnerHex: "#313F50",
            LightSurfaceHex: "#EDF2F8",
            LightPanelHex: "#F6F9FD",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#E3ECF7",
            AccentHex: "#3274C2",
            ProgressHex: "#06B025",
            CardCornerRadius: 4,
            ButtonCornerRadius: 3,
            RecommendedBackdrop: "Acrylic"),
        new(
            Id: "Nord",
            DisplayName: "Nord Frost",
            Description: "Arctic slate & cool frost cyan",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#242933",
            DarkPanelHex: "#2E3440",
            DarkCardHex: "#353C4A",
            DarkCardInnerHex: "#3E4758",
            LightSurfaceHex: "#ECEFF4",
            LightPanelHex: "#F4F6FA",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#E5E9F0",
            AccentHex: "#5E81AC",
            ProgressHex: "#88C0D0",
            CardCornerRadius: 10,
            ButtonCornerRadius: 8,
            RecommendedBackdrop: "None"),
        new(
            Id: "Dracula",
            DisplayName: "Dracula Neon",
            Description: "Midnight violet with electric purple & neon green",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#1E1F29",
            DarkPanelHex: "#252734",
            DarkCardHex: "#2B2E3D",
            DarkCardInnerHex: "#363A4F",
            LightSurfaceHex: "#F6F4FA",
            LightPanelHex: "#FBF9FE",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#EFEBF8",
            AccentHex: "#BD93F9",
            ProgressHex: "#50FA7B",
            CardCornerRadius: 12,
            ButtonCornerRadius: 10,
            RecommendedBackdrop: "None"),
        new(
            Id: "Catppuccin",
            DisplayName: "Catppuccin Mocha",
            Description: "Soft velvet espresso & pastel lavender",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#181825",
            DarkPanelHex: "#1E1E2E",
            DarkCardHex: "#262637",
            DarkCardInnerHex: "#313244",
            LightSurfaceHex: "#EFF1F5",
            LightPanelHex: "#F7F8FB",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#E6E9EF",
            AccentHex: "#CBA6F7",
            ProgressHex: "#94E2D5",
            CardCornerRadius: 12,
            ButtonCornerRadius: 9,
            RecommendedBackdrop: "None"),
        new(
            Id: "Sunset",
            DisplayName: "Sunset Amber",
            Description: "Warm obsidian with golden amber glow",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#191614",
            DarkPanelHex: "#221E1B",
            DarkCardHex: "#2B2521",
            DarkCardInnerHex: "#372F2A",
            LightSurfaceHex: "#FAF6F2",
            LightPanelHex: "#FDFBF8",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#F5ECE2",
            AccentHex: "#D97706",
            ProgressHex: "#F59E0B",
            CardCornerRadius: 10,
            ButtonCornerRadius: 8,
            RecommendedBackdrop: "None"),
        new(
            Id: "HighContrast",
            DisplayName: "High Contrast",
            Description: "Maximum readability pure ink & razor borders",
            RecommendedMode: "Dark",
            DarkSurfaceHex: "#000000",
            DarkPanelHex: "#0B0D12",
            DarkCardHex: "#11151E",
            DarkCardInnerHex: "#1B2230",
            LightSurfaceHex: "#FFFFFF",
            LightPanelHex: "#F8FAFC",
            LightCardHex: "#FFFFFF",
            LightCardInnerHex: "#E2E8F0",
            AccentHex: "#38BDF8",
            ProgressHex: "#22D3EE",
            CardCornerRadius: 4,
            ButtonCornerRadius: 4,
            RecommendedBackdrop: "None")
    ];

    public static ThemePresetDefinition ResolvePreset(string? presetId)
    {
        if (!string.IsNullOrWhiteSpace(presetId))
        {
            foreach (var p in BuiltInPresets)
            {
                if (string.Equals(p.Id, presetId.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return p;
                }
            }
        }

        return BuiltInPresets[0];
    }

    public static bool IsSolid(double windowOpacity) => windowOpacity >= 0.995;

    public static AppearancePalette Build(
        bool isDark,
        string? accentHex,
        double windowOpacity,
        string? backdropType,
        double cardOpacity,
        double cardTintStrength,
        bool useSystemAccent = false,
        int backdropBlurStrength = 60,
        string? themePreset = null,
        string? customSurfaceHex = null,
        string? customCardHex = null,
        string? customProgressHex = null)
    {
        var preset = ResolvePreset(themePreset);
        var isHighContrast = string.Equals(preset.Id, "HighContrast", StringComparison.OrdinalIgnoreCase);

        var solid = IsSolid(windowOpacity);
        var hasBackdrop = !string.IsNullOrWhiteSpace(backdropType) &&
                          !string.Equals(backdropType, "None", StringComparison.OrdinalIgnoreCase);
        var blurFactor = hasBackdrop && !solid
            ? Math.Clamp(backdropBlurStrength, 0, 100) / 100.0
            : 0.0;

        var o = Math.Clamp(windowOpacity, 0.30, 1.0);
        var cardAlpha = Math.Clamp(cardOpacity, 0.40, 1.0);
        var tint = Math.Clamp(cardTintStrength, 0.0, 0.40);
        var accent = useSystemAccent
            ? SystemParameters.WindowGlassColor
            : ParseColor(string.IsNullOrWhiteSpace(accentHex) ? preset.AccentHex : accentHex);

        var baseSurface = TryParseColor(customSurfaceHex, out var customSurf)
            ? customSurf
            : ParseColor(isDark ? preset.DarkSurfaceHex : preset.LightSurfaceHex);
        var basePanel = TryParseColor(customSurfaceHex, out var customPanelSurf)
            ? Mix(customPanelSurf, isDark ? Colors.White : Colors.Black, isDark ? 0.04 : 0.02)
            : ParseColor(isDark ? preset.DarkPanelHex : preset.LightPanelHex);
        var baseCard = TryParseColor(customCardHex, out var customCard)
            ? customCard
            : ParseColor(isDark ? preset.DarkCardHex : preset.LightCardHex);
        var baseInner = TryParseColor(customCardHex, out var customCardForInner)
            ? Mix(customCardForInner, isDark ? Colors.White : Colors.Black, isDark ? 0.06 : 0.04)
            : ParseColor(isDark ? preset.DarkCardInnerHex : preset.LightCardInnerHex);

        var progressFill = TryParseColor(customProgressHex, out var customProg)
            ? customProg
            : (string.Equals(preset.Id, "Default", StringComparison.OrdinalIgnoreCase) && !useSystemAccent
                ? accent
                : ParseColor(preset.ProgressHex));

        var frostColor = isDark ? Color.FromRgb(0x2D, 0x34, 0x42) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        var surfaceRgb = isHighContrast ? baseSurface : Mix(baseSurface, accent, 0.035);
        if (blurFactor > 0)
        {
            surfaceRgb = Mix(surfaceRgb, frostColor, blurFactor * 0.16);
        }

        var surfaceAlpha = solid ? 1.0 : o;
        var panelAlpha = solid ? 1.0 : Math.Clamp(o * 0.30, 0.08, 0.45);

        var windowSurface = WithAlpha(surfaceRgb, surfaceAlpha);
        var panel = WithAlpha(isHighContrast ? basePanel : Mix(basePanel, accent, tint * 0.45), panelAlpha);
        var card = WithAlpha(isHighContrast ? baseCard : Mix(baseCard, accent, tint), cardAlpha);
        var cardInner = WithAlpha(isHighContrast ? baseInner : Mix(baseInner, accent, Math.Min(0.5, tint * 1.4)), Math.Max(0.45, cardAlpha));
        var cardBorder = isHighContrast
            ? WithAlpha(isDark ? Colors.White : Colors.Black, 0.72)
            : WithAlpha(
                Mix(isDark ? Colors.White : Colors.Black, accent, Math.Min(1.0, tint * 4.0)),
                (isDark ? 0.16 : 0.10) + tint);

        return new AppearancePalette(windowSurface, panel, card, cardInner, cardBorder, accent, progressFill);
    }

    public static Color Mix(Color a, Color b, double t)
    {
        var clamped = Math.Clamp(t, 0.0, 1.0);
        var r = (byte)Math.Round((a.R * (1.0 - clamped)) + (b.R * clamped));
        var g = (byte)Math.Round((a.G * (1.0 - clamped)) + (b.G * clamped));
        var bl = (byte)Math.Round((a.B * (1.0 - clamped)) + (b.B * clamped));
        return Color.FromArgb(255, r, g, bl);
    }

    public static Color WithAlpha(Color c, double alpha)
    {
        var a = (byte)Math.Round(Math.Clamp(alpha, 0.0, 1.0) * 255.0);
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    public static bool TryParseColor(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var normalized = hex.Trim();
        if (!normalized.StartsWith('#'))
        {
            normalized = "#" + normalized;
        }

        try
        {
            if (ColorConverter.ConvertFromString(normalized) is Color parsed)
            {
                color = parsed;
                return true;
            }
        }
        catch (FormatException)
        {
            // Invalid hex string.
        }

        return false;
    }

    public static Color ParseColor(string? hex) =>
        TryParseColor(hex, out var parsed) ? parsed : Color.FromRgb(0x25, 0x63, 0xEB);
}
