using System.Buffers;
using System.Security.Cryptography;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Engine;

/// <summary>
/// Computes per-block SHA-256 digests and identifies exact corrupted <see cref="ByteRange"/> intervals
/// so the engine can re-download only damaged byte ranges instead of discarding a large file.
/// </summary>
public static class BlockIntegrityVerifier
{
    public const int DefaultBlockSizeBytes = 1_048_576; // 1 MB blocks

    public static async Task<IReadOnlyList<string>> ComputeBlockHashesAsync(
        string filePath,
        int blockSizeBytes = DefaultBlockSizeBytes,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        var blockSize = Math.Clamp(blockSizeBytes, 4096, 16 * 1024 * 1024);

        var hashes = new List<string>();
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            65_536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            while (true)
            {
                var read = await ReadBlockFullAsync(stream, buffer, blockSize, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                var hash = SHA256.HashData(buffer.AsSpan(0, read));
                hashes.Add(Convert.ToHexString(hash).ToLowerInvariant());
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return hashes;
    }

    public static async Task<IReadOnlyList<ByteRange>> FindCorruptRangesAsync(
        string filePath,
        IReadOnlyList<string> expectedBlockHashes,
        int blockSizeBytes = DefaultBlockSizeBytes,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(expectedBlockHashes);

        if (expectedBlockHashes.Count == 0)
        {
            return [];
        }

        var blockSize = Math.Clamp(blockSizeBytes, 4096, 16 * 1024 * 1024);
        var corrupt = new List<ByteRange>();

        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            65_536,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var fileLength = stream.Length;
        var buffer = ArrayPool<byte>.Shared.Rent(blockSize);
        try
        {
            for (var i = 0; i < expectedBlockHashes.Count; i++)
            {
                var start = (long)i * blockSize;
                var read = await ReadBlockFullAsync(stream, buffer, blockSize, ct).ConfigureAwait(false);
                if (read == 0)
                {
                    var expectedEnd = Math.Max(start, ((long)expectedBlockHashes.Count * blockSize) - 1);
                    corrupt.Add(new ByteRange(start, expectedEnd));
                    break;
                }

                var actualHash = Convert.ToHexString(SHA256.HashData(buffer.AsSpan(0, read))).ToLowerInvariant();
                if (!string.Equals(actualHash, expectedBlockHashes[i].Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    var end = Math.Min(fileLength - 1, start + read - 1);
                    if (end >= start)
                    {
                        corrupt.Add(new ByteRange(start, end));
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return MergeRanges(corrupt, fileLength);
    }

    public static IReadOnlyList<ByteRange> MergeRanges(IReadOnlyList<ByteRange> ranges, long totalBytes)
    {
        ArgumentNullException.ThrowIfNull(ranges);
        if (ranges.Count == 0 || totalBytes <= 0)
        {
            return [];
        }

        var clamped = new List<ByteRange>(ranges.Count);
        foreach (var r in ranges)
        {
            var s = Math.Clamp(r.StartOffset, 0, totalBytes - 1);
            var e = Math.Clamp(r.EndOffset, 0, totalBytes - 1);
            if (e >= s)
            {
                clamped.Add(new ByteRange(s, e));
            }
        }

        if (clamped.Count == 0)
        {
            return [];
        }

        clamped.Sort(static (a, b) => a.StartOffset.CompareTo(b.StartOffset));
        var merged = new List<ByteRange>(clamped.Count) { clamped[0] };

        for (var i = 1; i < clamped.Count; i++)
        {
            var prev = merged[^1];
            var cur = clamped[i];
            if (cur.StartOffset <= prev.EndOffset + 1)
            {
                merged[^1] = new ByteRange(prev.StartOffset, Math.Max(prev.EndOffset, cur.EndOffset));
            }
            else
            {
                merged.Add(cur);
            }
        }

        return merged;
    }

    private static async Task<int> ReadBlockFullAsync(Stream stream, byte[] buffer, int count, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < count)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(totalRead, count - totalRead), ct).ConfigureAwait(false);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
        }

        return totalRead;
    }
}
