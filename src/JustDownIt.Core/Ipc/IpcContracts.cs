using System.Buffers.Binary;
using System.Text;
using System.Text.Json.Serialization;

namespace JustDownIt.Core.Ipc;

public static class IpcMessageFraming
{
    public const int MaxFrameBytes = 1_048_576;

    public static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new byte[4];
        var total = 0;
        while (total < 4)
        {
            var read = await stream.ReadAsync(header.AsMemory(total, 4 - total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return total == 0 ? null : throw new EndOfStreamException("Incomplete IPC frame header.");
            }

            total += read;
        }

        var len = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (len == 0 || len > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid IPC frame length: {len}.");
        }

        var payload = new byte[len];
        await stream.ReadExactlyAsync(payload, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(payload);
    }

    public static async Task WriteFrameAsync(Stream stream, string json, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrEmpty(json);

        var payload = Encoding.UTF8.GetBytes(json);
        if (payload.Length > MaxFrameBytes)
        {
            throw new InvalidDataException($"IPC frame exceeds {MaxFrameBytes} bytes.");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }
}

public sealed class IpcEnvelope
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = string.Empty;

    [JsonPropertyName("requestId")]
    public string? RequestId { get; set; }

    [JsonPropertyName("url")]
    public string? Url { get; set; }

    [JsonPropertyName("filename")]
    public string? Filename { get; set; }

    [JsonPropertyName("cookies")]
    public string? Cookies { get; set; }

    [JsonPropertyName("userAgent")]
    public string? UserAgent { get; set; }

    [JsonPropertyName("referer")]
    public string? Referer { get; set; }

    [JsonPropertyName("mimeType")]
    public string? MimeType { get; set; }

    [JsonPropertyName("fileSize")]
    public long? FileSize { get; set; }

    [JsonPropertyName("headers")]
    public Dictionary<string, string>? Headers { get; set; }

    [JsonPropertyName("pageUrl")]
    public string? PageUrl { get; set; }

    [JsonPropertyName("pageTitle")]
    public string? PageTitle { get; set; }

    [JsonPropertyName("streamUrl")]
    public string? StreamUrl { get; set; }

    [JsonPropertyName("streamType")]
    public string? StreamType { get; set; }

    [JsonPropertyName("formatPreset")]
    public string? FormatPreset { get; set; }
}

public sealed record SniffedMediaIpcPayload(
    string PageUrl,
    string PageTitle,
    string StreamUrl,
    string StreamType,
    IReadOnlyDictionary<string, string>? Headers);

public sealed record BrowserConfigSyncPayload(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("requestId")] string? RequestId,
    [property: JsonPropertyName("interceptEnabled")] bool InterceptEnabled,
    [property: JsonPropertyName("minFileSizeBytes")] long MinFileSizeBytes,
    [property: JsonPropertyName("monitoredExtensions")] IReadOnlyList<string> MonitoredExtensions,
    [property: JsonPropertyName("ignoredDomains")] IReadOnlyList<string>? IgnoredDomains = null);

public static class ExtensionFilterRules
{
    private static readonly char[] Separators = [',', ';', '\r', '\n', '\t', ' '];

    public static IReadOnlyList<string> ParseDomains(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var normalized = token.Trim();
            if (normalized.Contains("://", StringComparison.Ordinal) &&
                Uri.TryCreate(normalized, UriKind.Absolute, out var uri))
            {
                normalized = uri.Host;
            }
            else
            {
                var slashIndex = normalized.IndexOf('/', StringComparison.Ordinal);
                if (slashIndex > 0)
                {
                    normalized = normalized[..slashIndex];
                }
            }

            normalized = normalized.TrimStart('*', '.').TrimEnd('.');
            if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
            {
                result.Add(normalized);
            }
        }

        return result;
    }

    public static IReadOnlyList<string> ParseExtensions(string? raw, IReadOnlyList<string> fallback)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var token in raw.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var cleaned = token.Trim().TrimStart('*');
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            if (!cleaned.StartsWith('.'))
            {
                cleaned = "." + cleaned;
            }

            if (cleaned.Length > 1 && seen.Add(cleaned))
            {
                result.Add(cleaned);
            }
        }

        return result.Count > 0 ? result : fallback;
    }
}

public sealed record IpcAckPayload(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("requestId")] string? RequestId,
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("downloadId")] string? DownloadId = null,
    [property: JsonPropertyName("message")] string? Message = null);
