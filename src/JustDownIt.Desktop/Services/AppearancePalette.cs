using System.Windows;
using System.Windows.Media;

namespace JustDownIt.Desktop.Services;

public sealed record AppearancePalette(
    Color WindowSurface,
    Color Panel,
    Color Card,
    Color CardInner,
    Color CardBorder,
    Color Accent);

/// <summary>
/// Builds cohesive Light/Dark surface, panel, card, border, and accent colors
/// supporting window transparency, card opacity, and accent tint blending (modeled after EzCompany).
/// </summary>
public static class AppearancePaletteBuilder
{
    public static bool IsSolid(double windowOpacity) => windowOpacity >= 0.995;

    public static AppearancePalette Build(
        bool isDark,
        string? accentHex,
        double windowOpacity,
        string? backdropType,
        double cardOpacity,
        double cardTintStrength,
        bool useSystemAccent = false,
        int backdropBlurStrength = 60)
    {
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
            : ParseColor(accentHex);

        var baseSurface = isDark ? Color.FromRgb(0x1B, 0x1D, 0x22) : Color.FromRgb(0xF3, 0xF4, 0xF7);
        var basePanel = isDark ? Color.FromRgb(0x22, 0x25, 0x2C) : Color.FromRgb(0xFA, 0xFA, 0xFC);
        var baseCard = isDark ? Color.FromRgb(0x2A, 0x2D, 0x35) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        var baseInner = isDark ? Color.FromRgb(0x33, 0x37, 0x3F) : Color.FromRgb(0xF2, 0xF4, 0xF8);

        var frostColor = isDark ? Color.FromRgb(0x2D, 0x34, 0x42) : Color.FromRgb(0xFF, 0xFF, 0xFF);
        var surfaceRgb = Mix(baseSurface, accent, 0.04);
        if (blurFactor > 0)
        {
            surfaceRgb = Mix(surfaceRgb, frostColor, blurFactor * 0.16);
        }

        var surfaceAlpha = solid ? 1.0 : o;
        var panelAlpha = solid ? 1.0 : Math.Clamp(o * 0.30, 0.08, 0.45);

        var windowSurface = WithAlpha(surfaceRgb, surfaceAlpha);
        var panel = WithAlpha(Mix(basePanel, accent, tint * 0.5), panelAlpha);
        var card = WithAlpha(Mix(baseCard, accent, tint), cardAlpha);
        var cardInner = WithAlpha(Mix(baseInner, accent, Math.Min(0.5, tint * 1.5)), Math.Max(0.45, cardAlpha));
        var cardBorder = WithAlpha(
            Mix(isDark ? Colors.White : Colors.Black, accent, Math.Min(1.0, tint * 4.0)),
            (isDark ? 0.16 : 0.10) + tint);

        return new AppearancePalette(windowSurface, panel, card, cardInner, cardBorder, accent);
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

    public static Color ParseColor(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return Color.FromRgb(0x25, 0x63, 0xEB);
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
                return parsed;
            }
        }
        catch (FormatException)
        {
            // Fallback below.
        }

        return Color.FromRgb(0x25, 0x63, 0xEB);
    }
}
