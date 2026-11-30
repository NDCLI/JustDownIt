using System.Buffers;
using Microsoft.Win32.SafeHandles;

namespace JustDownIt.Core.Engine;

/// <summary>
/// Thread-safe Zero-Merge file writer backed by <see cref="RandomAccess"/> and pre-allocation.
/// Multiple workers write concurrently to exact byte offsets without post-download merging.
/// </summary>
public sealed class ZeroMergeFileWriter : IAsyncDisposable, IDisposable
{
    private readonly SafeFileHandle _handle;
    private int _disposed;

    public ZeroMergeFileWriter(string filePath, long totalBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        FilePath = filePath;

        if (totalBytes > 0 && !File.Exists(filePath))
        {
            try
            {
                _handle = File.OpenHandle(
                    filePath,
                    FileMode.CreateNew,
                    FileAccess.ReadWrite,
                    FileShare.ReadWrite,
                    FileOptions.Asynchronous,
                    preallocationSize: totalBytes);
                RandomAccess.SetLength(_handle, totalBytes);
                return;
            }
            catch (IOException)
            {
                // Fallback if file already exists or filesystem rejects preallocation hints.
            }
            catch (UnauthorizedAccessException)
            {
                // Fallback without preallocation hint.
            }
        }

        _handle = File.OpenHandle(
            filePath,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.ReadWrite,
            FileOptions.Asynchronous);

        if (totalBytes > 0 && RandomAccess.GetLength(_handle) < totalBytes)
        {
            RandomAccess.SetLength(_handle, totalBytes);
        }
    }

    public string FilePath { get; }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return RandomAccess.WriteAsync(_handle, buffer, offset, ct);
    }

    public ChunkBufferedWriter CreateBufferedWriter(int flushThresholdBytes, Action<long> onFlushed)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return new ChunkBufferedWriter(this, flushThresholdBytes, onFlushed);
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _handle.Dispose();
        }
    }

    /// <summary>
    /// Rents a pooled buffer (1 MB-4 MB) per active worker to batch contiguous writes
    /// and minimize SSD wakeups and GC allocations.
    /// </summary>
    public sealed class ChunkBufferedWriter : IAsyncDisposable, IDisposable
    {
        private readonly ZeroMergeFileWriter _owner;
        private readonly Action<long> _onFlushed;
        private byte[]? _buffer;
        private readonly int _flushThreshold;
        private int _bufferedLength;
        private long _bufferStartOffset = -1;
        private bool _disposed;

        internal ChunkBufferedWriter(ZeroMergeFileWriter owner, int flushThresholdBytes, Action<long> onFlushed)
        {
            _owner = owner;
            _onFlushed = onFlushed ?? throw new ArgumentNullException(nameof(onFlushed));
            _flushThreshold = Math.Clamp(flushThresholdBytes, 65_536, 4_194_304);
            _buffer = ArrayPool<byte>.Shared.Rent(_flushThreshold);
        }

        public async ValueTask AppendAsync(long fileOffset, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (data.IsEmpty)
            {
                return;
            }

            var buffer = _buffer ?? throw new ObjectDisposedException(nameof(ChunkBufferedWriter));
            var sourceOffset = 0;

            while (sourceOffset < data.Length)
            {
                if (_bufferedLength > 0 && fileOffset != _bufferStartOffset + _bufferedLength)
                {
                    await FlushAsync(ct).ConfigureAwait(false);
                }

                if (_bufferedLength == 0)
                {
                    _bufferStartOffset = fileOffset;
                }

                var spaceLeft = _flushThreshold - _bufferedLength;
                var toCopy = Math.Min(spaceLeft, data.Length - sourceOffset);

                data.Slice(sourceOffset, toCopy).CopyTo(buffer.AsMemory(_bufferedLength, toCopy));
                _bufferedLength += toCopy;
                sourceOffset += toCopy;
                fileOffset += toCopy;

                if (_bufferedLength >= _flushThreshold)
                {
                    await FlushAsync(ct).ConfigureAwait(false);
                }
            }
        }

        public async ValueTask FlushAsync(CancellationToken ct)
        {
            if (_disposed || _bufferedLength == 0 || _buffer is null)
            {
                return;
            }

            var length = _bufferedLength;
            var startOffset = _bufferStartOffset;

            await _owner.WriteAsync(startOffset, _buffer.AsMemory(0, length), ct).ConfigureAwait(false);

            _bufferedLength = 0;
            _bufferStartOffset = -1;
            _onFlushed(startOffset + length);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var rented = Interlocked.Exchange(ref _buffer, null);
            if (rented is not null)
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }
    }
}
