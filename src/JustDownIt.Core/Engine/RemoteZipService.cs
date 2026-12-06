using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Engine;

public sealed record RemoteZipEntry(
    int Index,
    string FullName,
    ushort CompressionMethod,
    long CompressedSize,
    long UncompressedSize,
    uint Crc32,
    long LocalHeaderOffset,
    bool IsDirectory)
{
    public bool IsSupportedMethod => CompressionMethod is 0 or 8;
}

public sealed record RemoteZipCatalog(
    string Url,
    long TotalArchiveBytes,
    IReadOnlyList<RemoteZipEntry> Entries);

public sealed record RemoteZipExtractResult(
    string EntryName,
    string OutputPath,
    long BytesWritten,
    bool CrcVerified);

public interface IRemoteZipService
{
    Task<RemoteZipCatalog> InspectAsync(
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        CancellationToken ct = default);

    Task<RemoteZipExtractResult> ExtractEntryAsync(
        RemoteZipCatalog catalog,
        RemoteZipEntry entry,
        string outputDirectory,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default);
}

/// <summary>
/// Inspects remote HTTP/HTTPS ZIP and ZIP64 archives by fetching only the End of Central Directory
/// and Central Directory via HTTP Range requests, allowing users to extract individual entries
/// without downloading the full archive. Enforces Zip-Bomb, path-traversal, and CRC-32 validation.
/// </summary>
public sealed class RemoteZipService : IRemoteZipService, IDisposable
{
    private const uint EocdSignature = 0x06054b50;
    private const uint Zip64LocatorSignature = 0x07064b50;
    private const uint Zip64EocdSignature = 0x06064b50;
    private const uint CentralDirHeaderSignature = 0x02014b50;
    private const uint LocalFileHeaderSignature = 0x04034b50;
    private const int MaxEocdSearchBytes = 65_557; // 22-byte EOCD + 65535-byte max comment
    private const long MaxCentralDirectoryBytes = 64L * 1024 * 1024; // 64 MB
    private const int MaxEntries = 100_000;
    private const long MaxSingleEntryBytes = 16L * 1024 * 1024 * 1024; // 16 GB safety ceiling
    private const double MaxSuspiciousRatio = 500.0;
    private const long SuspiciousRatioSizeThreshold = 256L * 1024 * 1024;

    private static readonly uint[] Crc32Table = BuildCrc32Table();
    private readonly HttpClient _directClient;

    public RemoteZipService()
    {
        _directClient = CreateClient(proxy: null);
    }

    public async Task<RemoteZipCatalog> InspectAsync(
        string url,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        var uri = new Uri(url.Trim(), UriKind.Absolute);
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Remote ZIP inspection only supports HTTP/HTTPS URLs.");
        }

        HttpClient? proxyClient = null;
        var client = GetClient(proxy, out proxyClient);

        try
        {
            var (finalUri, totalBytes) = await ProbeRemoteSizeAsync(client, uri, headers, cookies, ct).ConfigureAwait(false);
            if (totalBytes < 22)
            {
                throw new InvalidDataException("Remote file is too small to be a valid ZIP archive.");
            }

            var tailLength = (int)Math.Min(totalBytes, MaxEocdSearchBytes);
            var tailStart = totalBytes - tailLength;
            var tail = await FetchRangeBytesAsync(client, finalUri, tailStart, totalBytes - 1, headers, cookies, ct)
                .ConfigureAwait(false);

            var eocdPos = FindEocdOffset(tail);
            if (eocdPos < 0)
            {
                throw new InvalidDataException("Remote file does not contain a valid ZIP End of Central Directory record.");
            }

            long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 12, 4));
            long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos + 16, 4));
            long totalEntries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdPos + 10, 2));

            // Check for ZIP64 End of Central Directory Locator (20 bytes right before EOCD).
            if (cdSize == uint.MaxValue || cdOffset == uint.MaxValue || totalEntries == ushort.MaxValue)
            {
                if (eocdPos < 20 || BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdPos - 20, 4)) != Zip64LocatorSignature)
                {
                    throw new InvalidDataException("ZIP64 sentinel encountered without a valid ZIP64 locator.");
                }

                var zip64EocdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(eocdPos - 12, 8));
                if (zip64EocdOffset < 0 || zip64EocdOffset + 56 > totalBytes)
                {
                    throw new InvalidDataException("ZIP64 EOCD offset is outside the remote archive bounds.");
                }

                var zip64Header = await FetchRangeBytesAsync(
                    client,
                    finalUri,
                    zip64EocdOffset,
                    zip64EocdOffset + 55,
                    headers,
                    cookies,
                    ct).ConfigureAwait(false);

                if (BinaryPrimitives.ReadUInt32LittleEndian(zip64Header.AsSpan(0, 4)) != Zip64EocdSignature)
                {
                    throw new InvalidDataException("Invalid ZIP64 End of Central Directory signature.");
                }

                totalEntries = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64Header.AsSpan(32, 8));
                cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64Header.AsSpan(40, 8));
                cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(zip64Header.AsSpan(48, 8));
            }

            if (cdSize <= 0 || cdSize > MaxCentralDirectoryBytes)
            {
                throw new InvalidDataException($"Remote ZIP Central Directory size ({cdSize:N0} bytes) exceeds safety limit.");
            }

            if (cdOffset < 0 || cdOffset + cdSize > totalBytes)
            {
                throw new InvalidDataException("Remote ZIP Central Directory lies outside the archive bounds.");
            }

            if (totalEntries > MaxEntries)
            {
                throw new InvalidDataException($"Remote ZIP entry count ({totalEntries:N0}) exceeds safety limit ({MaxEntries:N0}).");
            }

            byte[] cdBytes;
            if (cdOffset >= tailStart && (cdOffset - tailStart) + cdSize <= tail.Length)
            {
                cdBytes = tail.AsSpan((int)(cdOffset - tailStart), (int)cdSize).ToArray();
            }
            else
            {
                cdBytes = await FetchRangeBytesAsync(
                    client,
                    finalUri,
                    cdOffset,
                    cdOffset + cdSize - 1,
                    headers,
                    cookies,
                    ct).ConfigureAwait(false);
            }

            var entries = ParseCentralDirectory(cdBytes, totalBytes);
            return new RemoteZipCatalog(finalUri.AbsoluteUri, totalBytes, entries);
        }
        finally
        {
            proxyClient?.Dispose();
        }
    }

    public async Task<RemoteZipExtractResult> ExtractEntryAsync(
        RemoteZipCatalog catalog,
        RemoteZipEntry entry,
        string outputDirectory,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        if (entry.IsDirectory)
        {
            throw new InvalidOperationException("Cannot extract a directory entry as a file.");
        }

        if (!entry.IsSupportedMethod)
        {
            throw new NotSupportedException($"Unsupported ZIP compression method {entry.CompressionMethod} (only Stored and Deflate are supported).");
        }

        ValidateZipBombSafety(entry.CompressedSize, entry.UncompressedSize);

        var safeRelativePath = SanitizeEntryPath(entry.FullName);
        var fullRoot = Path.GetFullPath(outputDirectory);
        var fullDestination = Path.GetFullPath(Path.Combine(fullRoot, safeRelativePath));
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        if (!fullDestination.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Refusing to extract ZIP entry outside target directory: {entry.FullName}");
        }

        var parentDir = Path.GetDirectoryName(fullDestination);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var uri = new Uri(catalog.Url, UriKind.Absolute);
        HttpClient? proxyClient = null;
        var client = GetClient(proxy, out proxyClient);

        try
        {
            // Fetch fixed 30-byte Local File Header first to determine exact variable header length.
            var lfhStart = entry.LocalHeaderOffset;
            if (lfhStart < 0 || lfhStart + 30 > catalog.TotalArchiveBytes)
            {
                throw new InvalidDataException("Local file header offset is out of bounds.");
            }

            var lfh = await FetchRangeBytesAsync(client, uri, lfhStart, lfhStart + 29, headers, cookies, ct)
                .ConfigureAwait(false);
            if (BinaryPrimitives.ReadUInt32LittleEndian(lfh.AsSpan(0, 4)) != LocalFileHeaderSignature)
            {
                throw new InvalidDataException("Invalid ZIP Local File Header signature.");
            }

            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh.AsSpan(26, 2));
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(lfh.AsSpan(28, 2));
            var dataStart = lfhStart + 30 + nameLen + extraLen;
            var dataEnd = dataStart + entry.CompressedSize - 1;

            if (entry.CompressedSize > 0 && (dataStart < 0 || dataEnd >= catalog.TotalArchiveBytes))
            {
                throw new InvalidDataException("Compressed entry payload lies outside archive bounds.");
            }

            var tempPath = fullDestination + ".jdi.part";
            long bytesWritten = 0;
            uint crc = 0xFFFFFFFF;

            try
            {
                if (entry.CompressedSize == 0 && entry.UncompressedSize == 0)
                {
                    await File.WriteAllBytesAsync(tempPath, [], ct).ConfigureAwait(false);
                }
                else
                {
                    using var req = CreateRequest(HttpMethod.Get, uri, headers, cookies);
                    req.Headers.Range = new RangeHeaderValue(dataStart, dataEnd);
                    using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                        .ConfigureAwait(false);

                    if (resp.StatusCode != HttpStatusCode.PartialContent)
                    {
                        throw new InvalidOperationException(
                            $"Remote server returned HTTP {(int)resp.StatusCode} instead of 206 Partial Content for entry payload.");
                    }

                    await using var netStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    Stream sourceStream = entry.CompressionMethod == 8
                        ? new DeflateStream(netStream, CompressionMode.Decompress, leaveOpen: true)
                        : netStream;

                    try
                    {
                        await using var outFile = new FileStream(
                            tempPath,
                            FileMode.Create,
                            FileAccess.Write,
                            FileShare.None,
                            65_536,
                            FileOptions.Asynchronous);

                        var buffer = new byte[65_536];
                        var maxAllowedBytes = entry.UncompressedSize > 0
                            ? Math.Min(MaxSingleEntryBytes, entry.UncompressedSize + 1024)
                            : MaxSingleEntryBytes;

                        while (true)
                        {
                            var read = await sourceStream.ReadAsync(buffer, ct).ConfigureAwait(false);
                            if (read <= 0)
                            {
                                break;
                            }

                            bytesWritten += read;
                            if (bytesWritten > maxAllowedBytes)
                            {
                                throw new InvalidDataException(
                                    $"Extracted entry '{entry.FullName}' exceeded declared size ({entry.UncompressedSize:N0} bytes) — aborted as potential Zip Bomb.");
                            }

                            crc = UpdateCrc32(crc, buffer.AsSpan(0, read));
                            await outFile.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                            if (entry.UncompressedSize > 0)
                            {
                                progress?.Report(Math.Clamp((double)bytesWritten / entry.UncompressedSize, 0.0, 1.0));
                            }
                        }

                        await outFile.FlushAsync(ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        if (!ReferenceEquals(sourceStream, netStream))
                        {
                            await sourceStream.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                }

                var finalCrc = ~crc;
                var crcVerified = finalCrc == entry.Crc32;
                if (!crcVerified)
                {
                    throw new InvalidDataException(
                        $"CRC-32 mismatch for '{entry.FullName}': expected 0x{entry.Crc32:x8}, computed 0x{finalCrc:x8}.");
                }

                File.Move(tempPath, fullDestination, overwrite: true);
                progress?.Report(1.0);
                return new RemoteZipExtractResult(entry.FullName, fullDestination, bytesWritten, crcVerified);
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
                catch
                {
                    // Best-effort temp cleanup.
                }

                throw;
            }
        }
        finally
        {
            proxyClient?.Dispose();
        }
    }

    internal static IReadOnlyList<RemoteZipEntry> ParseCentralDirectory(ReadOnlySpan<byte> cdBytes, long totalArchiveBytes)
    {
        var entries = new List<RemoteZipEntry>();
        var pos = 0;
        var index = 0;

        while (pos + 46 <= cdBytes.Length)
        {
            var sig = BinaryPrimitives.ReadUInt32LittleEndian(cdBytes.Slice(pos, 4));
            if (sig != CentralDirHeaderSignature)
            {
                break;
            }

            if (entries.Count >= MaxEntries)
            {
                throw new InvalidDataException($"Remote ZIP exceeds maximum allowed entry count ({MaxEntries:N0}).");
            }

            var flags = BinaryPrimitives.ReadUInt16LittleEndian(cdBytes.Slice(pos + 8, 2));
            var method = BinaryPrimitives.ReadUInt16LittleEndian(cdBytes.Slice(pos + 10, 2));
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(cdBytes.Slice(pos + 16, 4));
            long compSize = BinaryPrimitives.ReadUInt32LittleEndian(cdBytes.Slice(pos + 20, 4));
            long uncompSize = BinaryPrimitives.ReadUInt32LittleEndian(cdBytes.Slice(pos + 24, 4));
            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(cdBytes.Slice(pos + 28, 2));
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(cdBytes.Slice(pos + 30, 2));
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(cdBytes.Slice(pos + 32, 2));
            long localOffset = BinaryPrimitives.ReadUInt32LittleEndian(cdBytes.Slice(pos + 42, 4));

            var recordEnd = pos + 46 + nameLen + extraLen + commentLen;
            if (recordEnd > cdBytes.Length)
            {
                throw new InvalidDataException("Truncated Central Directory entry.");
            }

            var nameSlice = cdBytes.Slice(pos + 46, nameLen);
            var isUtf8 = (flags & (1 << 11)) != 0;
            var rawName = (isUtf8 ? Encoding.UTF8 : Encoding.Latin1).GetString(nameSlice);

            if (extraLen > 0 && (compSize == uint.MaxValue || uncompSize == uint.MaxValue || localOffset == uint.MaxValue))
            {
                var extraSlice = cdBytes.Slice(pos + 46 + nameLen, extraLen);
                ParseZip64ExtraField(extraSlice, ref uncompSize, ref compSize, ref localOffset);
            }

            if (localOffset >= 0 && localOffset < totalArchiveBytes)
            {
                var isDir = rawName.EndsWith('/') || rawName.EndsWith('\\');
                entries.Add(new RemoteZipEntry(
                    Index: index++,
                    FullName: rawName,
                    CompressionMethod: method,
                    CompressedSize: compSize,
                    UncompressedSize: uncompSize,
                    Crc32: crc,
                    LocalHeaderOffset: localOffset,
                    IsDirectory: isDir));
            }

            pos = recordEnd;
        }

        return entries;
    }

    internal static int FindEocdOffset(ReadOnlySpan<byte> tail)
    {
        for (var i = tail.Length - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.Slice(i, 4)) == EocdSignature)
            {
                var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(tail.Slice(i + 20, 2));
                if (i + 22 + commentLen == tail.Length)
                {
                    return i;
                }
            }
        }

        return -1;
    }

    internal static string SanitizeEntryPath(string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName))
        {
            throw new InvalidOperationException("ZIP entry name is empty.");
        }

        var normalized = entryName.Replace('\\', '/').TrimStart('/');
        var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanParts = new List<string>(parts.Length);
        var invalidFileChars = Path.GetInvalidFileNameChars();

        foreach (var part in parts)
        {
            if (part is "." or ".." || part.Contains(':'))
            {
                throw new InvalidOperationException($"Unsafe path segment '{part}' in ZIP entry '{entryName}'.");
            }

            var cleaned = new string(part.Select(c => invalidFileChars.Contains(c) ? '_' : c).ToArray()).Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                cleaned = "_";
            }

            cleanParts.Add(cleaned);
        }

        if (cleanParts.Count == 0)
        {
            throw new InvalidOperationException($"ZIP entry '{entryName}' resolved to an empty path.");
        }

        return Path.Combine(cleanParts.ToArray());
    }

    internal static void ValidateZipBombSafety(long compressedSize, long uncompressedSize)
    {
        if (compressedSize < 0 || uncompressedSize < 0)
        {
            throw new InvalidDataException("Negative entry sizes in ZIP header.");
        }

        if (uncompressedSize > MaxSingleEntryBytes)
        {
            throw new InvalidDataException($"ZIP entry uncompressed size ({uncompressedSize:N0} bytes) exceeds 16 GB safety limit.");
        }

        if (uncompressedSize >= SuspiciousRatioSizeThreshold && compressedSize > 0)
        {
            var ratio = (double)uncompressedSize / compressedSize;
            if (ratio > MaxSuspiciousRatio)
            {
                throw new InvalidDataException(
                    $"Aborted extraction: suspicious compression ratio {ratio:F1}x for {uncompressedSize:N0}-byte entry (Zip Bomb protection).");
            }
        }
    }

    private static void ParseZip64ExtraField(
        ReadOnlySpan<byte> extra,
        ref long uncompressedSize,
        ref long compressedSize,
        ref long localHeaderOffset)
    {
        var pos = 0;
        while (pos + 4 <= extra.Length)
        {
            var headerId = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(pos, 2));
            var dataSize = BinaryPrimitives.ReadUInt16LittleEndian(extra.Slice(pos + 2, 2));
            pos += 4;
            if (pos + dataSize > extra.Length)
            {
                break;
            }

            if (headerId == 0x0001)
            {
                var fieldPos = pos;
                var fieldEnd = pos + dataSize;
                if (uncompressedSize == uint.MaxValue && fieldPos + 8 <= fieldEnd)
                {
                    uncompressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(fieldPos, 8));
                    fieldPos += 8;
                }

                if (compressedSize == uint.MaxValue && fieldPos + 8 <= fieldEnd)
                {
                    compressedSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(fieldPos, 8));
                    fieldPos += 8;
                }

                if (localHeaderOffset == uint.MaxValue && fieldPos + 8 <= fieldEnd)
                {
                    localHeaderOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(extra.Slice(fieldPos, 8));
                }

                return;
            }

            pos += dataSize;
        }
    }

    private static async Task<(Uri FinalUri, long TotalBytes)> ProbeRemoteSizeAsync(
        HttpClient client,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        CancellationToken ct)
    {
        using (var headReq = CreateRequest(HttpMethod.Head, uri, headers, cookies))
        using (var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
        {
            if (headResp.IsSuccessStatusCode &&
                headResp.Content.Headers.ContentLength is long len &&
                len > 0 &&
                headResp.Headers.AcceptRanges.Any(static r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase)))
            {
                return (headResp.RequestMessage?.RequestUri ?? uri, len);
            }
        }

        using var rangeReq = CreateRequest(HttpMethod.Get, uri, headers, cookies);
        rangeReq.Headers.Range = new RangeHeaderValue(0, 0);
        using var rangeResp = await client.SendAsync(rangeReq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (rangeResp.StatusCode != HttpStatusCode.PartialContent ||
            rangeResp.Content.Headers.ContentRange?.Length is not long total ||
            total <= 0)
        {
            throw new NotSupportedException("Remote server does not support HTTP byte-range requests required for Remote ZIP inspection.");
        }

        return (rangeResp.RequestMessage?.RequestUri ?? uri, total);
    }

    private static async Task<byte[]> FetchRangeBytesAsync(
        HttpClient client,
        Uri uri,
        long from,
        long to,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        CancellationToken ct)
    {
        using var req = CreateRequest(HttpMethod.Get, uri, headers, cookies);
        req.Headers.Range = new RangeHeaderValue(from, to);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new InvalidOperationException($"Remote server returned HTTP {(int)resp.StatusCode} instead of 206 Partial Content.");
        }

        var expected = (int)(to - from + 1);
        var data = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (data.Length < expected)
        {
            throw new InvalidDataException($"Remote server returned {data.Length} bytes for requested range {from}-{to} (expected {expected}).");
        }

        return data;
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies)
    {
        var req = new HttpRequestMessage(method, uri);
        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    req.Headers.TryAddWithoutValidation(key, value);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(cookies))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        if (req.Headers.UserAgent.Count == 0)
        {
            req.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        }

        return req;
    }

    private HttpClient GetClient(ProxyConfig? proxy, out HttpClient? disposableProxyClient)
    {
        var webProxy = proxy?.ToWebProxy();
        if (webProxy is null)
        {
            disposableProxyClient = null;
            return _directClient;
        }

        disposableProxyClient = CreateClient(webProxy);
        return disposableProxyClient;
    }

    private static HttpClient CreateClient(IWebProxy? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseCookies = false,
            Proxy = proxy,
            UseProxy = proxy is not null,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (var b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    public void Dispose() => _directClient.Dispose();
}
