using System.Text.RegularExpressions;

namespace JustDownIt.Core.Eco;

public static partial class ClipboardUrlParser
{
    [GeneratedRegex(
        @"(?i)\b(?:https?|ftps?|sftp)://[^\s<>""'\)\]]+|\bmagnet:\?[^\s<>""'\)\]]+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    public static IReadOnlyList<string> ExtractDownloadableUrls(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var matches = UrlPattern().Matches(text);
        if (matches.Count == 0)
        {
            return [];
        }

        var results = new List<string>(matches.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (Match match in matches)
        {
            var candidate = match.Value.TrimEnd('.', ',', ';', ':', '!', '?');
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (candidate.StartsWith("magnet:?", StringComparison.OrdinalIgnoreCase))
            {
                if (seen.Add(candidate))
                {
                    results.Add(candidate);
                }

                continue;
            }

            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) &&
                !string.IsNullOrWhiteSpace(uri.Host) &&
                seen.Add(uri.AbsoluteUri))
            {
                results.Add(uri.AbsoluteUri);
            }
        }

        return results;
    }
}
