using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;

namespace JustDownIt.Desktop.Services;

public sealed record ImportedThemePayload(
    string Name,
    string ThemeMode,
    string? ThemePreset,
    string? AccentColorHex,
    string? CustomSurfaceColorHex,
    string? CustomCardColorHex,
    string? CustomProgressColorHex,
    string? FontFamilyName = null,
    double? BaseFontSize = null,
    double? CardCornerRadius = null,
    double? ButtonCornerRadius = null,
    double? CardPadding = null,
    string? WindowBackdrop = null,
    int? BackdropBlurStrength = null,
    double? WindowOpacity = null,
    double? CardOpacity = null,
    double? CardTintStrength = null,
    string? UiDensity = null);

/// <summary>
/// Imports themes from JustDownIt <c>.json</c>, Base16/Base24 <c>.yaml</c> schemes,
/// and pywal <c>colors.json</c> files with automatic Light/Dark detection.
/// </summary>
public static partial class ExternalThemeImporter
{
    public static ImportedThemePayload ParseFileContent(string fileName, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        var ext = System.IO.Path.GetExtension(fileName ?? string.Empty).ToLowerInvariant();
        if (ext is ".yaml" or ".yml")
        {
            return ParseBase16Yaml(fileName ?? "Base16", content);
        }

        using var doc = JsonDocument.Parse(content);
        var root = doc.RootElement;

        // Detect pywal colors.json shape: { "special": { "background": ... }, "colors": { "color1": ... } }
        if (root.TryGetProperty("special", out var special) &&
            root.TryGetProperty("colors", out var colors))
        {
            return ParsePywalJson(fileName ?? "pywal", root, special, colors);
        }

        return ParseJustDownItJson(fileName ?? "Custom", root);
    }

    internal static ImportedThemePayload ParseBase16Yaml(string fallbackName, string yaml)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? name = null;

        foreach (var rawLine in yaml.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.StartsWith('#'))
            {
                continue;
            }

            var match = YamlKeyValRegex().Match(line);
            if (!match.Success)
            {
                continue;
            }

            var key = match.Groups["key"].Value.Trim();
            var val = match.Groups["val"].Value.Trim().Trim('"', '\'');
            var commentIdx = val.IndexOf(" #", StringComparison.Ordinal);
            if (commentIdx > 0)
            {
                val = val[..commentIdx].Trim().Trim('"', '\'');
            }

            if (key.Equals("scheme", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                name = val;
            }
            else if (key.StartsWith("base", StringComparison.OrdinalIgnoreCase) && val.Length >= 6)
            {
                map[key] = EnsureHashPrefix(val);
            }
        }

        if (!map.TryGetValue("base00", out var base00))
        {
            throw new InvalidDataException("Not a valid Base16 YAML scheme (missing base00).");
        }

        map.TryGetValue("base01", out var base01);
        map.TryGetValue("base0D", out var base0D);
        map.TryGetValue("base0B", out var base0B);

        var isDark = IsColorDark(base00);
        return new ImportedThemePayload(
            Name: string.IsNullOrWhiteSpace(name) ? System.IO.Path.GetFileNameWithoutExtension(fallbackName) : name,
            ThemeMode: isDark ? "Dark" : "Light",
            ThemePreset: "Default",
            AccentColorHex: base0D ?? "#2563EB",
            CustomSurfaceColorHex: base00,
            CustomCardColorHex: base01 ?? base00,
            CustomProgressColorHex: base0B ?? base0D ?? "#22C55E");
    }

    private static ImportedThemePayload ParsePywalJson(
        string fallbackName,
        JsonElement root,
        JsonElement special,
        JsonElement colors)
    {
        var bg = special.TryGetProperty("background", out var bgEl) ? EnsureHashPrefix(bgEl.GetString()) : "#1B1D22";
        var accent = colors.TryGetProperty("color4", out var c4) ? EnsureHashPrefix(c4.GetString()) : "#2563EB";
        var progress = colors.TryGetProperty("color2", out var c2) ? EnsureHashPrefix(c2.GetString()) : accent;
        var card = AppearancePaletteBuilder.TryParseColor(bg, out var bgColor)
            ? ToHex(AppearancePaletteBuilder.Mix(bgColor, IsColorDark(bg) ? Colors.White : Colors.Black, 0.08))
            : bg;

        var wallpaperName = root.TryGetProperty("wallpaper", out var wp) && wp.GetString() is { } wpPath
            ? System.IO.Path.GetFileNameWithoutExtension(wpPath)
            : System.IO.Path.GetFileNameWithoutExtension(fallbackName);

        return new ImportedThemePayload(
            Name: string.IsNullOrWhiteSpace(wallpaperName) ? "pywal" : $"pywal ({wallpaperName})",
            ThemeMode: IsColorDark(bg) ? "Dark" : "Light",
            ThemePreset: "Default",
            AccentColorHex: accent,
            CustomSurfaceColorHex: bg,
            CustomCardColorHex: card,
            CustomProgressColorHex: progress);
    }

    private static ImportedThemePayload ParseJustDownItJson(string fallbackName, JsonElement root)
    {
        return new ImportedThemePayload(
            Name: System.IO.Path.GetFileNameWithoutExtension(fallbackName),
            ThemeMode: root.TryGetProperty("Theme", out var p) && p.GetString() is { } v1 ? v1 : "Dark",
            ThemePreset: root.TryGetProperty("ThemePreset", out p) ? p.GetString() : null,
            AccentColorHex: root.TryGetProperty("AccentColorHex", out p) ? p.GetString() : null,
            CustomSurfaceColorHex: root.TryGetProperty("CustomSurfaceColorHex", out p) ? p.GetString() : null,
            CustomCardColorHex: root.TryGetProperty("CustomCardColorHex", out p) ? p.GetString() : null,
            CustomProgressColorHex: root.TryGetProperty("CustomProgressColorHex", out p) ? p.GetString() : null,
            FontFamilyName: root.TryGetProperty("FontFamilyName", out p) ? p.GetString() : null,
            BaseFontSize: root.TryGetProperty("BaseFontSize", out p) && p.TryGetDouble(out var d1) ? d1 : null,
            CardCornerRadius: root.TryGetProperty("CardCornerRadius", out p) && p.TryGetDouble(out var d2) ? d2 : null,
            ButtonCornerRadius: root.TryGetProperty("ButtonCornerRadius", out p) && p.TryGetDouble(out var d3) ? d3 : null,
            CardPadding: root.TryGetProperty("CardPadding", out p) && p.TryGetDouble(out var d4) ? d4 : null,
            WindowBackdrop: root.TryGetProperty("WindowBackdrop", out p) ? p.GetString() : null,
            BackdropBlurStrength: root.TryGetProperty("BackdropBlurStrength", out p) && p.TryGetInt32(out var i1) ? i1 : null,
            WindowOpacity: root.TryGetProperty("WindowOpacity", out p) && p.TryGetDouble(out var d5) ? d5 : null,
            CardOpacity: root.TryGetProperty("CardOpacity", out p) && p.TryGetDouble(out var d6) ? d6 : null,
            CardTintStrength: root.TryGetProperty("CardTintStrength", out p) && p.TryGetDouble(out var d7) ? d7 : null,
            UiDensity: root.TryGetProperty("UiDensity", out p) ? p.GetString() : null);
    }

    private static string EnsureHashPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "#2563EB";
        }

        var t = raw.Trim();
        return t.StartsWith('#') ? t.ToUpperInvariant() : "#" + t.ToUpperInvariant();
    }

    private static bool IsColorDark(string hex)
    {
        if (!AppearancePaletteBuilder.TryParseColor(hex, out var c))
        {
            return true;
        }

        var luminance = (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
        return luminance < 0.5;
    }

    private static string ToHex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    [GeneratedRegex(@"^(?<key>[A-Za-z0-9_-]+)\s*:\s*(?<val>.+)$")]
    private static partial Regex YamlKeyValRegex();
}
