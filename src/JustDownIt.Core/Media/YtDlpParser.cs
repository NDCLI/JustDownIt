using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Media;

public static partial class YtDlpParser
{
    [GeneratedRegex(
        @"^\[download\]\s+(?<pct>\d+(?:\.\d+)?)%\s+of\s+~?(?<total>\d+(?:\.\d+)?)(?<tunit>[KMGTP]?i?B)\s+at\s+(?<speed>\d+(?:\.\d+)?)(?<sunit>[KMGTP]?i?B)/s(?:\s+ETA\s+(?<eta>\d{2}:\d{2}(?::\d{2})?))?",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProgressRegex();

    public static MediaInfo ParseInfoJson(string json, string sourceUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        var title = root.TryGetProperty("title", out var tProp) && tProp.ValueKind == JsonValueKind.String
            ? tProp.GetString() ?? "Untitled Media"
            : "Untitled Media";

        var uploader = root.TryGetProperty("uploader", out var uProp) && uProp.ValueKind == JsonValueKind.String
            ? uProp.GetString()
            : null;

        TimeSpan? duration = root.TryGetProperty("duration", out var dProp) && dProp.TryGetDouble(out var secs)
            ? TimeSpan.FromSeconds(secs)
            : null;

        var thumbnail = root.TryGetProperty("thumbnail", out var thProp) && thProp.ValueKind == JsonValueKind.String
            ? thProp.GetString()
            : null;

        var formats = new List<MediaFormatOption>();
        if (root.TryGetProperty("formats", out var fArray) && fArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fArray.EnumerateArray())
            {
                var formatId = f.TryGetProperty("format_id", out var idProp) ? idProp.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(formatId))
                {
                    continue;
                }

                var ext = f.TryGetProperty("ext", out var extProp) ? extProp.GetString() ?? "mp4" : "mp4";
                int? width = f.TryGetProperty("width", out var wProp) && wProp.TryGetInt32(out var w) ? w : null;
                int? height = f.TryGetProperty("height", out var hProp) && hProp.TryGetInt32(out var h) ? h : null;
                double? fps = f.TryGetProperty("fps", out var fpsProp) && fpsProp.TryGetDouble(out var fv) ? fv : null;
                var vcodec = f.TryGetProperty("vcodec", out var vcProp) ? vcProp.GetString() : null;
                var acodec = f.TryGetProperty("acodec", out var acProp) ? acProp.GetString() : null;
                var hdr = f.TryGetProperty("dynamic_range", out var drProp) ? drProp.GetString() : null;

                long? size = null;
                if (f.TryGetProperty("filesize", out var fsProp) && fsProp.TryGetInt64(out var fs))
                {
                    size = fs;
                }
                else if (f.TryGetProperty("filesize_approx", out var fsaProp) && fsaProp.TryGetInt64(out var fsa))
                {
                    size = fsa;
                }

                var resLabel = height.HasValue ? $"{height.Value}p" : "Audio";
                var fpsLabel = fps.HasValue && fps.Value >= 48 ? $"{Math.Round(fps.Value)}fps" : string.Empty;
                var hdrLabel = !string.IsNullOrWhiteSpace(hdr) && !string.Equals(hdr, "SDR", StringComparison.OrdinalIgnoreCase)
                    ? hdr
                    : string.Empty;
                var display = string.Join(" · ", new[] { resLabel, ext.ToUpperInvariant(), fpsLabel, hdrLabel, vcodec ?? acodec ?? string.Empty }
                    .Where(static s => !string.IsNullOrWhiteSpace(s) && !string.Equals(s, "none", StringComparison.OrdinalIgnoreCase)));

                formats.Add(new MediaFormatOption(formatId, ext, height, width, fps, vcodec, acodec, hdr, size, display));
            }
        }

        formats.Sort(static (a, b) => (b.Height ?? 0).CompareTo(a.Height ?? 0));

        var subtitles = new List<string>();
        if (root.TryGetProperty("subtitles", out var subObj) && subObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in subObj.EnumerateObject())
            {
                subtitles.Add(prop.Name);
            }
        }

        return new MediaInfo(sourceUrl, title, uploader, duration, thumbnail, formats, subtitles);
    }

    public static bool TryParseProgressLine(string? line, out MediaProgressUpdate? update)
    {
        update = null;
        if (string.IsNullOrWhiteSpace(line))
        {
            return false;
        }

        var match = ProgressRegex().Match(line.Trim());
        if (!match.Success)
        {
            return false;
        }

        if (!double.TryParse(match.Groups["pct"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) ||
            !double.TryParse(match.Groups["total"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var totalVal) ||
            !double.TryParse(match.Groups["speed"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var speedVal))
        {
            return false;
        }

        var totalBytes = (long)Math.Round(totalVal * GetUnitMultiplier(match.Groups["tunit"].Value));
        var downloadedBytes = (long)Math.Round(totalBytes * (Math.Clamp(pct, 0.0, 100.0) / 100.0));
        var speedBps = speedVal * GetUnitMultiplier(match.Groups["sunit"].Value);

        TimeSpan? eta = null;
        if (match.Groups["eta"].Success)
        {
            var etaText = match.Groups["eta"].Value;
            if (TimeSpan.TryParseExact(
                    etaText,
                    [@"mm\:ss", @"hh\:mm\:ss"],
                    CultureInfo.InvariantCulture,
                    out var parsedEta))
            {
                eta = parsedEta;
            }
        }

        update = new MediaProgressUpdate(pct, totalBytes, downloadedBytes, speedBps, eta);
        return true;
    }

    private static double GetUnitMultiplier(string unit) => unit.ToUpperInvariant() switch
    {
        "B" => 1,
        "KB" => 1_000,
        "KIB" => 1_024,
        "MB" => 1_000_000,
        "MIB" => 1_048_576,
        "GB" => 1_000_000_000,
        "GIB" => 1_073_741_824,
        "TB" => 1_000_000_000_000,
        "TIB" => 1_099_511_627_776,
        _ => 1
    };
}
