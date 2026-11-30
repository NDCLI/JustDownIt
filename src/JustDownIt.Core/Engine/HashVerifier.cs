using System.Buffers;
using System.Security.Cryptography;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Engine;

public sealed class HashVerifier : IHashVerifier
{
    private const int ReadBufferSize = 262_144; // 256 KB

    public async Task<string> ComputeAsync(
        string filePath,
        HashAlgorithmType algorithm,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        using var hasher = CreateIncrementalHash(algorithm);
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            ReadBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var totalLength = stream.Length;
        long totalRead = 0;
        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);

        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, ReadBufferSize), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                hasher.AppendData(buffer, 0, read);
                totalRead += read;

                if (progress is not null && totalLength > 0)
                {
                    progress.Report((double)totalRead / totalLength);
                }
            }

            var hashBytes = hasher.GetHashAndReset();
            return Convert.ToHexString(hashBytes).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<HashVerificationResult> VerifyAsync(
        string filePath,
        HashAlgorithmType algorithm,
        string expectedHash,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedHash);

        var normalizedExpected = expectedHash.Trim().ToLowerInvariant();
        var actual = await ComputeAsync(filePath, algorithm, progress, ct).ConfigureAwait(false);
        var isMatch = string.Equals(actual, normalizedExpected, StringComparison.OrdinalIgnoreCase);

        return new HashVerificationResult(isMatch, algorithm, normalizedExpected, actual);
    }

    private static IncrementalHash CreateIncrementalHash(HashAlgorithmType algorithm)
    {
        // MD5 and SHA1 are intentionally supported solely for verifying external file integrity checksums.
#pragma warning disable CA5350, CA5351
        return algorithm switch
        {
            HashAlgorithmType.Md5 => IncrementalHash.CreateHash(HashAlgorithmName.MD5),
            HashAlgorithmType.Sha1 => IncrementalHash.CreateHash(HashAlgorithmName.SHA1),
            HashAlgorithmType.Sha256 => IncrementalHash.CreateHash(HashAlgorithmName.SHA256),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "Unsupported hash algorithm.")
        };
#pragma warning restore CA5350, CA5351
    }
}
