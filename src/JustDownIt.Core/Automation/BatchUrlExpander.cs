using System.Globalization;
using System.Text.RegularExpressions;
using JustDownIt.Core.Abstractions;

namespace JustDownIt.Core.Automation;

/// <summary>
/// Expands batch URL lists and numeric/alphabetic wildcard ranges
/// (e.g., <c>https://example.com/part_[01-50].zip</c>, <c>img_[1-10:2].jpg</c>, <c>vol_[a-e].rar</c>).
/// </summary>
public sealed partial class BatchUrlExpander : IBatchUrlExpander
{
    [GeneratedRegex(
        @"\[(?<start>\d+)-(?<end>\d+)(?::(?<step>\d+))?\]|\[(?<cstart>[A-Za-z])-(?<cend>[A-Za-z])\]",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex WildcardRegex();

    public IReadOnlyList<string> ExpandPattern(string pattern, int maxResults = 5000)
    {
        if (string.IsNullOrWhiteSpace(pattern) || maxResults <= 0)
        {
            return [];
        }

        var trimmed = pattern.Trim();
        var match = WildcardRegex().Match(trimmed);
        if (!match.Success)
        {
            return Uri.TryCreate(trimmed, UriKind.Absolute, out _) ? [trimmed] : [];
        }

        var results = new List<string>();
        ExpandRecursive(trimmed, results, maxResults);
        return results;
    }

    public IReadOnlyList<string> ParseFromText(string rawText, int maxResults = 5000)
    {
        if (string.IsNullOrWhiteSpace(rawText) || maxResults <= 0)
        {
            return [];
        }

        var results = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var lines = rawText.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (line.StartsWith('#'))
            {
                continue;
            }

            foreach (var expanded in ExpandPattern(line, maxResults - results.Count))
            {
                if (Uri.TryCreate(expanded, UriKind.Absolute, out _) && seen.Add(expanded))
                {
                    results.Add(expanded);
                    if (results.Count >= maxResults)
                    {
                        return results;
                    }
                }
            }
        }

        return results;
    }

    public async Task<IReadOnlyList<string>> ImportFromFileAsync(
        string filePath,
        int maxResults = 5000,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var content = await File.ReadAllTextAsync(filePath, ct).ConfigureAwait(false);
        return ParseFromText(content, maxResults);
    }

    private static void ExpandRecursive(string current, List<string> results, int maxResults)
    {
        if (results.Count >= maxResults)
        {
            return;
        }

        var match = WildcardRegex().Match(current);
        if (!match.Success)
        {
            if (Uri.TryCreate(current, UriKind.Absolute, out _))
            {
                results.Add(current);
            }

            return;
        }

        foreach (var token in EnumerateMatchValues(match))
        {
            if (results.Count >= maxResults)
            {
                break;
            }

            var next = string.Concat(
                current.AsSpan(0, match.Index),
                token,
                current.AsSpan(match.Index + match.Length));

            ExpandRecursive(next, results, maxResults);
        }
    }

    private static IEnumerable<string> EnumerateMatchValues(Match match)
    {
        if (match.Groups["start"].Success)
        {
            var startText = match.Groups["start"].Value;
            var endText = match.Groups["end"].Value;
            if (!int.TryParse(startText, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ||
                !int.TryParse(endText, NumberStyles.None, CultureInfo.InvariantCulture, out var end))
            {
                yield break;
            }

            var step = 1;
            if (match.Groups["step"].Success &&
                int.TryParse(match.Groups["step"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedStep) &&
                parsedStep > 0)
            {
                step = parsedStep;
            }

            var width = startText.Length > 1 && startText.StartsWith('0')
                ? startText.Length
                : 0;

            if (start <= end)
            {
                for (var i = start; i <= end; i += step)
                {
                    yield return width > 0
                        ? i.ToString("D" + width.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                        : i.ToString(CultureInfo.InvariantCulture);
                }
            }
            else
            {
                for (var i = start; i >= end; i -= step)
                {
                    yield return width > 0
                        ? i.ToString("D" + width.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture)
                        : i.ToString(CultureInfo.InvariantCulture);
                }
            }

            yield break;
        }

        var cStart = match.Groups["cstart"].Value[0];
        var cEnd = match.Groups["cend"].Value[0];
        if (cStart <= cEnd)
        {
            for (var c = cStart; c <= cEnd; c++)
            {
                yield return c.ToString();
            }
        }
        else
        {
            for (var c = cStart; c >= cEnd; c--)
            {
                yield return c.ToString();
            }
        }
    }
}
