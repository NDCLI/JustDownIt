using System.Buffers.Binary;
using System.Text;

namespace JustDownIt.NativeHost;

/// <summary>
/// Implements the standard 4-byte Little-Endian length-prefixed UTF-8 JSON framing
/// used by Chrome/Edge/Brave/Firefox Native Messaging and the Named Pipe bridge.
/// </summary>
public static class NativeMessageFraming
{
    public const int MaxFrameBytes = 1_048_576;

    public static async Task<string?> ReadFrameAsync(Stream stream, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        var header = new byte[4];
        var headerRead = await ReadAtLeastAsync(stream, header, ct).ConfigureAwait(false);
        if (headerRead == 0)
        {
            return null;
        }

        if (headerRead < 4)
        {
            throw new EndOfStreamException("Incomplete 4-byte Native Messaging length header.");
        }

        var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length == 0 || length > MaxFrameBytes)
        {
            throw new InvalidDataException($"Invalid Native Messaging frame length: {length}.");
        }

        var payload = new byte[length];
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
            throw new InvalidDataException($"Frame exceeds maximum size ({payload.Length} > {MaxFrameBytes}).");
        }

        var header = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(header, (uint)payload.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(payload, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ReadAtLeastAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return total;
            }

            total += read;
        }

        return total;
    }
}
