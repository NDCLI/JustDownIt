using System.Diagnostics;

namespace JustDownIt.Core.Engine;

/// <summary>
/// Coordinates dynamic RAM budgeting and adaptive slow-disk backpressure across concurrent
/// file writers so gigabit downloads targeting slow HDDs, USB drives, or NAS shares never
/// spike memory or trigger out-of-memory errors.
/// </summary>
public sealed class DiskBackpressureController
{
    public const long MinRamCapBytes = 16L * 1024 * 1024;    // 16 MB
    public const long MaxRamCapBytes = 1024L * 1024 * 1024;  // 1 GB
    public const long DefaultRamCapBytes = 128L * 1024 * 1024; // 128 MB

    private readonly object _sync = new();
    private readonly Queue<Waiter> _waiters = new();
    private long _maxInFlightBytes;
    private long _inFlightBytes;
    private double _ewmaDiskWriteBps;
    private long _totalBytesFlushed;
    private int _backpressureEventCount;

    public DiskBackpressureController(long maxInFlightBytes = DefaultRamCapBytes)
    {
        _maxInFlightBytes = Math.Clamp(maxInFlightBytes, MinRamCapBytes, MaxRamCapBytes);
    }

    public long MaxInFlightBytes
    {
        get => Volatile.Read(ref _maxInFlightBytes);
        set
        {
            var clamped = Math.Clamp(value, MinRamCapBytes, MaxRamCapBytes);
            lock (_sync)
            {
                _maxInFlightBytes = clamped;
                DrainWaitersLocked();
            }
        }
    }

    public long InFlightBytes => Volatile.Read(ref _inFlightBytes);

    public double EstimatedDiskWriteBps
    {
        get
        {
            lock (_sync)
            {
                return _ewmaDiskWriteBps;
            }
        }
    }

    public long TotalBytesFlushed => Volatile.Read(ref _totalBytesFlushed);

    public int BackpressureEventCount => Volatile.Read(ref _backpressureEventCount);

    public bool IsSlowDiskDetected
    {
        get
        {
            lock (_sync)
            {
                return _ewmaDiskWriteBps > 0 && _ewmaDiskWriteBps < 20_000_000.0 && _inFlightBytes >= _maxInFlightBytes / 2;
            }
        }
    }

    /// <summary>
    /// Reserves <paramref name="byteCount"/> from the global in-flight write RAM budget,
    /// awaiting cleanly (zero CPU spin) when disk flushes lag behind network intake.
    /// </summary>
    public ValueTask<WriteBudgetLease> AcquireAsync(int byteCount, CancellationToken ct = default)
    {
        var requested = Math.Max(0, byteCount);
        if (requested == 0)
        {
            return ValueTask.FromResult(new WriteBudgetLease(this, 0));
        }

        lock (_sync)
        {
            // Always allow at least one write through when nothing is in flight to avoid deadlock
            // even if a single buffer exceeds a tiny cap.
            if (_waiters.Count == 0 && (_inFlightBytes == 0 || _inFlightBytes + requested <= _maxInFlightBytes))
            {
                _inFlightBytes += requested;
                return ValueTask.FromResult(new WriteBudgetLease(this, requested));
            }

            Interlocked.Increment(ref _backpressureEventCount);
            var waiter = new Waiter(requested);
            _waiters.Enqueue(waiter);
            return WaitAsync(waiter, ct);
        }
    }

    private async ValueTask<WriteBudgetLease> WaitAsync(Waiter waiter, CancellationToken ct)
    {
        using var reg = ct.CanBeCanceled
            ? ct.Register(static state =>
            {
                var w = (Waiter)state!;
                w.TryCancel();
            }, waiter)
            : default;

        try
        {
            await waiter.Task.ConfigureAwait(false);
            return new WriteBudgetLease(this, waiter.RequestedBytes);
        }
        catch (OperationCanceledException)
        {
            lock (_sync)
            {
                if (waiter.Granted)
                {
                    _inFlightBytes = Math.Max(0, _inFlightBytes - waiter.RequestedBytes);
                    DrainWaitersLocked();
                }
            }

            throw;
        }
    }

    /// <summary>
    /// Releases reserved write RAM and updates the EWMA disk write throughput metric.
    /// </summary>
    public void Release(int byteCount, TimeSpan? writeDuration = null)
    {
        if (byteCount <= 0)
        {
            return;
        }

        lock (_sync)
        {
            _inFlightBytes = Math.Max(0, _inFlightBytes - byteCount);
            _totalBytesFlushed += byteCount;

            if (writeDuration is { TotalSeconds: > 0.0001 } elapsed)
            {
                var sampleBps = byteCount / elapsed.TotalSeconds;
                _ewmaDiskWriteBps = _ewmaDiskWriteBps <= 0
                    ? sampleBps
                    : (_ewmaDiskWriteBps * 0.75) + (sampleBps * 0.25);
            }

            DrainWaitersLocked();
        }
    }

    /// <summary>
    /// Computes an adaptive flush threshold that shrinks slightly under slow-disk pressure
    /// to keep tail latency predictable without thrashing small writes.
    /// </summary>
    public int RecommendFlushSize(int baseFlushSizeBytes)
    {
        var clamped = Math.Clamp(baseFlushSizeBytes, 65_536, 4_194_304);
        lock (_sync)
        {
            if (_ewmaDiskWriteBps > 0 && _ewmaDiskWriteBps < 15_000_000.0)
            {
                return Math.Clamp(clamped / 2, 131_072, 1_048_576);
            }
        }

        return clamped;
    }

    private void DrainWaitersLocked()
    {
        while (_waiters.Count > 0)
        {
            var next = _waiters.Peek();
            if (next.IsCanceled)
            {
                _waiters.Dequeue();
                continue;
            }

            if (_inFlightBytes == 0 || _inFlightBytes + next.RequestedBytes <= _maxInFlightBytes)
            {
                _waiters.Dequeue();
                if (next.TryGrant())
                {
                    _inFlightBytes += next.RequestedBytes;
                }
            }
            else
            {
                break;
            }
        }
    }

    public readonly struct WriteBudgetLease : IDisposable
    {
        private readonly DiskBackpressureController? _owner;
        private readonly int _bytes;
        private readonly long _startTimestamp;

        internal WriteBudgetLease(DiskBackpressureController owner, int bytes)
        {
            _owner = owner;
            _bytes = bytes;
            _startTimestamp = Stopwatch.GetTimestamp();
        }

        public void Dispose()
        {
            if (_owner is not null && _bytes > 0)
            {
                var elapsed = Stopwatch.GetElapsedTime(_startTimestamp);
                _owner.Release(_bytes, elapsed);
            }
        }
    }

    private sealed class Waiter
    {
        private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _state; // 0 = pending, 1 = granted, 2 = canceled

        public Waiter(int requestedBytes)
        {
            RequestedBytes = requestedBytes;
        }

        public int RequestedBytes { get; }
        public Task Task => _tcs.Task;
        public bool Granted => Volatile.Read(ref _state) == 1;
        public bool IsCanceled => Volatile.Read(ref _state) == 2;

        public bool TryGrant()
        {
            if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
            {
                _tcs.TrySetResult();
                return true;
            }

            return false;
        }

        public void TryCancel()
        {
            if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
            {
                _tcs.TrySetCanceled();
            }
        }
    }
}
