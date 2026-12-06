using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace JustDownIt.Core.Engine;

/// <summary>
/// Thread-safe Zero-Merge file writer backed by <see cref="RandomAccess"/>, Windows NTFS sparse
/// pre-allocation (eliminating synchronous zero-fill stalls on out-of-order chunk writes), and
/// ping-pong double-buffered async disk flushes so network workers never stall waiting for SSD I/O.
/// </summary>
public sealed partial class ZeroMergeFileWriter : IAsyncDisposable, IDisposable
{
    private const uint FsctlSetSparse = 0x000900C4;
    private const long SparseThresholdBytes = 4 * 1024 * 1024; // 4 MB

    private readonly SafeFileHandle _handle;
    private readonly DiskBackpressureController? _backpressure;
    private int _disposed;

    public ZeroMergeFileWriter(string filePath, long totalBytes, DiskBackpressureController? backpressure = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _backpressure = backpressure;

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
                    preallocationSize: totalBytes >= SparseThresholdBytes ? 0 : totalBytes);

                if (totalBytes >= SparseThresholdBytes)
                {
                    TryMarkSparse(_handle);
                }

                RandomAccess.SetLength(_handle, totalBytes);
                return;
            }
            catch (IOException)
            {
                // Fallback if file already exists or filesystem rejects creation hints.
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
            if (totalBytes >= SparseThresholdBytes)
            {
                TryMarkSparse(_handle);
            }

            RandomAccess.SetLength(_handle, totalBytes);
        }
    }

    public string FilePath { get; }
    public DiskBackpressureController? Backpressure => _backpressure;

    public long GetLength()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return RandomAccess.GetLength(_handle);
    }

    public async ValueTask<bool> ReadExactAsync(long offset, Memory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (offset < 0 || buffer.IsEmpty)
        {
            return false;
        }

        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await RandomAccess.ReadAsync(_handle, buffer.Slice(totalRead), offset + totalRead, ct)
                .ConfigureAwait(false);
            if (read <= 0)
            {
                return false;
            }

            totalRead += read;
        }

        return true;
    }

    public ValueTask WriteAsync(long offset, ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return RandomAccess.WriteAsync(_handle, buffer, offset, ct);
    }

    public ChunkBufferedWriter CreateBufferedWriter(int flushThresholdBytes, Action<long> onFlushed)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var effectiveFlush = _backpressure?.RecommendFlushSize(flushThresholdBytes) ?? flushThresholdBytes;
        return new ChunkBufferedWriter(this, effectiveFlush, onFlushed);
    }

    private static void TryMarkSparse(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            _ = DeviceIoControl(
                handle,
                FsctlSetSparse,
                nint.Zero,
                0,
                nint.Zero,
                0,
                out _,
                nint.Zero);
        }
        catch (Exception)
        {
            // Non-NTFS filesystems (FAT32/exFAT) do not support sparse files; proceed normally.
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle hDevice,
        uint dwIoControlCode,
        nint lpInBuffer,
        uint nInBufferSize,
        nint lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        nint lpOverlapped);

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
    /// Ping-pong double-buffered writer per worker: overlaps SSD writes in the background
    /// while the worker immediately resumes reading from the TCP socket.
    /// </summary>
    public sealed class ChunkBufferedWriter : IAsyncDisposable, IDisposable
    {
        private readonly ZeroMergeFileWriter _owner;
        private readonly Action<long> _onFlushed;
        private readonly int _flushThreshold;
        private byte[]? _activeBuffer;
        private byte[]? _flushingBuffer;
        private Task? _pendingFlushTask;
        private int _bufferedLength;
        private long _bufferStartOffset = -1;
        private bool _disposed;

        internal ChunkBufferedWriter(ZeroMergeFileWriter owner, int flushThresholdBytes, Action<long> onFlushed)
        {
            _owner = owner;
            _onFlushed = onFlushed ?? throw new ArgumentNullException(nameof(onFlushed));
            _flushThreshold = Math.Clamp(flushThresholdBytes, 65_536, 4_194_304);
            _activeBuffer = ArrayPool<byte>.Shared.Rent(_flushThreshold);
            _flushingBuffer = ArrayPool<byte>.Shared.Rent(_flushThreshold);
        }

        public async ValueTask AppendAsync(long fileOffset, ReadOnlyMemory<byte> data, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (data.IsEmpty)
            {
                return;
            }

            var sourceOffset = 0;

            while (sourceOffset < data.Length)
            {
                if (_bufferedLength > 0 && fileOffset != _bufferStartOffset + _bufferedLength)
                {
                    await DispatchActiveBufferAsync(ct).ConfigureAwait(false);
                }

                if (_bufferedLength == 0)
                {
                    _bufferStartOffset = fileOffset;
                }

                var buffer = _activeBuffer ?? throw new ObjectDisposedException(nameof(ChunkBufferedWriter));
                var spaceLeft = _flushThreshold - _bufferedLength;
                var toCopy = Math.Min(spaceLeft, data.Length - sourceOffset);

                data.Slice(sourceOffset, toCopy).CopyTo(buffer.AsMemory(_bufferedLength, toCopy));
                _bufferedLength += toCopy;
                sourceOffset += toCopy;
                fileOffset += toCopy;

                if (_bufferedLength >= _flushThreshold)
                {
                    await DispatchActiveBufferAsync(ct).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Awaits any in-flight background write, swaps buffers, and launches an asynchronous
        /// disk write so the caller immediately returns to network reads without stalling.
        /// </summary>
        private async ValueTask DispatchActiveBufferAsync(CancellationToken ct)
        {
            if (_disposed || _bufferedLength == 0 || _activeBuffer is null || _flushingBuffer is null)
            {
                return;
            }

            await AwaitPendingFlushAsync().ConfigureAwait(false);

            var length = _bufferedLength;
            var startOffset = _bufferStartOffset;

            // Reserve RAM write budget before launching async disk I/O (slow-disk backpressure).
            var lease = _owner._backpressure is not null
                ? await _owner._backpressure.AcquireAsync(length, ct).ConfigureAwait(false)
                : default;

            // Swap ping-pong buffers so the network worker can immediately fill the other buffer.
            (_activeBuffer, _flushingBuffer) = (_flushingBuffer, _activeBuffer);
            _bufferedLength = 0;
            _bufferStartOffset = -1;

            var writeBuffer = _flushingBuffer;
            _pendingFlushTask = WriteAndNotifyAsync(writeBuffer, startOffset, length, lease, ct);
        }

        private async Task WriteAndNotifyAsync(
            byte[] buffer,
            long startOffset,
            int length,
            DiskBackpressureController.WriteBudgetLease lease,
            CancellationToken ct)
        {
            try
            {
                await _owner.WriteAsync(startOffset, buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                _onFlushed(startOffset + length);
            }
            finally
            {
                lease.Dispose();
            }
        }

        private async ValueTask AwaitPendingFlushAsync()
        {
            var pending = _pendingFlushTask;
            if (pending is not null)
            {
                _pendingFlushTask = null;
                await pending.ConfigureAwait(false);
            }
        }

        public async ValueTask FlushAsync(CancellationToken ct)
        {
            if (_disposed)
            {
                return;
            }

            await AwaitPendingFlushAsync().ConfigureAwait(false);

            if (_bufferedLength == 0 || _activeBuffer is null)
            {
                return;
            }

            var length = _bufferedLength;
            var startOffset = _bufferStartOffset;

            using var lease = _owner._backpressure is not null
                ? await _owner._backpressure.AcquireAsync(length, ct).ConfigureAwait(false)
                : default;

            await _owner.WriteAsync(startOffset, _activeBuffer.AsMemory(0, length), ct).ConfigureAwait(false);

            _bufferedLength = 0;
            _bufferStartOffset = -1;
            _onFlushed(startOffset + length);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var pending = _pendingFlushTask;
            _pendingFlushTask = null;
            if (pending is not null)
            {
                try
                {
                    await pending.ConfigureAwait(false);
                }
                catch
                {
                    // Ensure pooled buffers are always returned safely after I/O completes.
                }
            }

            ReturnBuffers();
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            var pending = _pendingFlushTask;
            _pendingFlushTask = null;
            if (pending is not null && !pending.IsCompleted)
            {
                try
                {
                    pending.GetAwaiter().GetResult();
                }
                catch
                {
                    // Ensure pooled buffers are never returned while RandomAccess.WriteAsync still reads them.
                }
            }

            ReturnBuffers();
        }

        private void ReturnBuffers()
        {
            var active = Interlocked.Exchange(ref _activeBuffer, null);
            if (active is not null)
            {
                ArrayPool<byte>.Shared.Return(active);
            }

            var flushing = Interlocked.Exchange(ref _flushingBuffer, null);
            if (flushing is not null)
            {
                ArrayPool<byte>.Shared.Return(flushing);
            }
        }
    }
}
