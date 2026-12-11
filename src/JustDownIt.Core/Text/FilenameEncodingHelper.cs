using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JustDownIt.Core.Text;

/// <summary>
/// Repairs and normalizes non-English filenames (Vietnamese, Japanese, Korean, Thai, Russian,
/// Chinese, German, etc.) across HTTP Content-Disposition headers, URLs, yt-dlp stdout pipes,
/// and legacy database rows so mojibake and decomposed NFD characters render cleanly.
/// </summary>
public static partial class FilenameEncodingHelper
{
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    // Windows-1252 code points 0x80..0x9F mapped back to their single byte values
    private static readonly Dictionary<char, byte> Win1252SpecialToByte = new()
    {
        ['\u20AC'] = 0x80, ['\u201A'] = 0x82, ['\u0192'] = 0x83, ['\u201E'] = 0x84,
        ['\u2026'] = 0x85, ['\u2020'] = 0x86, ['\u2021'] = 0x87, ['\u02C6'] = 0x88,
        ['\u2030'] = 0x89, ['\u0160'] = 0x8A, ['\u2039'] = 0x8B, ['\u0152'] = 0x8C,
        ['\u017D'] = 0x8E, ['\u2018'] = 0x91, ['\u2019'] = 0x92, ['\u201C'] = 0x93,
        ['\u201D'] = 0x94, ['\u2022'] = 0x95, ['\u2013'] = 0x96, ['\u2014'] = 0x97,
        ['\u02DC'] = 0x98, ['\u2122'] = 0x99, ['\u0161'] = 0x9A, ['\u203A'] = 0x9B,
        ['\u0153'] = 0x9C, ['\u017E'] = 0x9E, ['\u0178'] = 0x9F
    };

    [GeneratedRegex(@"=\?(?<charset>[^?]+)\?(?<enc>[BbQq])\?(?<text>[^?]*)\?=", RegexOptions.CultureInvariant)]
    private static partial Regex Rfc2047Regex();

    [GeneratedRegex(@"%[0-9A-Fa-f]{2}", RegexOptions.CultureInvariant)]
    private static partial Regex PercentEncodedRegex();

    public static string NormalizeFilename(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var value = raw.Trim();

        // 1. Decode RFC 2047 encoded words (e.g. =?UTF-8?B?...?= or =?UTF-8?Q?...?=)
        if (value.Contains("=?", StringComparison.Ordinal))
        {
            value = DecodeRfc2047(value);
        }

        // 2. Decode leftover UTF-8 percent-encoded sequences (e.g. %E1%BB%8B)
        if (PercentEncodedRegex().IsMatch(value))
        {
            try
            {
                var unescaped = Uri.UnescapeDataString(value);
                if (!string.IsNullOrWhiteSpace(unescaped))
                {
                    value = unescaped;
                }
            }
            catch (UriFormatException)
            {
                // Keep original value if percent sequence is literal.
            }
        }

        // 3. Repair UTF-8-bytes-misread-as-Latin1/Windows-1252 mojibake (up to 2 passes for double-encoded headers)
        for (var pass = 0; pass < 2; pass++)
        {
            var repaired = TryRepairLatin1Utf8Mojibake(value);
            if (repaired is null)
            {
                break;
            }

            value = repaired;
        }

        // 4. Normalize decomposed NFD (macOS/web) -> composed NFC so Vietnamese/Korean/Japanese render cleanly
        try
        {
            value = value.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Keep unnormalized string if malformed surrogate pair.
        }

        // 5. Strip invisible bidi/control spoofing characters
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if (ch is >= '\u202A' and <= '\u202E' || ch is >= '\u2066' and <= '\u2069' || char.IsControl(ch))
            {
                continue;
            }

            sb.Append(ch);
        }

        return sb.ToString().Trim();
    }

    private static string DecodeRfc2047(string input)
    {
        return Rfc2047Regex().Replace(input, static match =>
        {
            var charset = match.Groups["charset"].Value.Trim();
            var enc = match.Groups["enc"].Value.ToUpperInvariant();
            var text = match.Groups["text"].Value;

            try
            {
                byte[] bytes;
                if (enc == "B")
                {
                    bytes = Convert.FromBase64String(text);
                }
                else
                {
                    bytes = DecodeQuotedPrintable(text);
                }

                var encoding = string.Equals(charset, "utf-8", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(charset, "utf8", StringComparison.OrdinalIgnoreCase)
                    ? Encoding.UTF8
                    : Encoding.GetEncoding(charset);
                return encoding.GetString(bytes);
            }
            catch
            {
                return match.Value;
            }
        });
    }

    private static byte[] DecodeQuotedPrintable(string text)
    {
        var output = new List<byte>(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '_')
            {
                output.Add((byte)' ');
            }
            else if (c == '=' && i + 2 < text.Length &&
                     byte.TryParse(text.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
            {
                output.Add(b);
                i += 2;
            }
            else
            {
                output.Add((byte)(c & 0xFF));
            }
        }

        return output.ToArray();
    }

    internal static string? TryRepairLatin1Utf8Mojibake(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return null;
        }

        var hasHighByte = false;
        var bytes = new byte[input.Length];

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (ch <= 0xFF)
            {
                bytes[i] = (byte)ch;
                if (ch >= 0x80)
                {
                    hasHighByte = true;
                }
            }
            else if (Win1252SpecialToByte.TryGetValue(ch, out var winByte))
            {
                bytes[i] = winByte;
                hasHighByte = true;
            }
            else
            {
                // Already contains true Unicode characters outside Latin-1/CP1252 (e.g. valid Vietnamese/CJK/Cyrillic/Thai).
                return null;
            }
        }

        if (!hasHighByte)
        {
            return null;
        }

        try
        {
            var decoded = StrictUtf8.GetString(bytes);
            // Valid UTF-8 multi-byte mojibake ALWAYS collapses into strictly fewer UTF-16 chars.
            if (decoded.Length < input.Length && !decoded.Contains('\uFFFD', StringComparison.Ordinal))
            {
                return decoded;
            }
        }
        catch (DecoderFallbackException)
        {
            // Not valid UTF-8 bytes — keep original Latin-1 text (e.g. valid German umlauts "Über.pdf").
        }

        return null;
    }
}
