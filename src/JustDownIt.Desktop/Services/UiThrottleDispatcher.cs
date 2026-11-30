using System.Diagnostics;

namespace JustDownIt.Desktop.Services;

/// <summary>
/// Throttles high-frequency engine snapshots to the configured UI cadence
/// (300 ms on AC, 1000 ms on DC / Battery Saver) while guaranteeing trailing delivery.
/// </summary>
public sealed class UiThrottleDispatcher<T> : IDisposable
{
    private readonly Func<int> _intervalMsProvider;
    private readonly Action<T> _deliver;
    private readonly Func<long> _nowMsProvider;
    private readonly object _sync = new();

    private long _lastDeliveredMs = long.MinValue;
    private bool _hasPending;
    private T? _pendingPayload;
    private Timer? _trailingTimer;
    private bool _disposed;

    public UiThrottleDispatcher(
        Func<int> intervalMsProvider,
        Action<T> deliver,
        Func<long>? nowMsProvider = null)
    {
        _intervalMsProvider = intervalMsProvider ?? throw new ArgumentNullException(nameof(intervalMsProvider));
        _deliver = deliver ?? throw new ArgumentNullException(nameof(deliver));
        _nowMsProvider = nowMsProvider ?? (() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);
    }

    public bool TrySubmit(T payload)
    {
        T? immediatePayload = default;
        var deliverNow = false;

        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            var intervalMs = Math.Max(50, _intervalMsProvider());
            var nowMs = _nowMsProvider();

            if (_lastDeliveredMs == long.MinValue || (nowMs - _lastDeliveredMs) >= intervalMs)
            {
                _lastDeliveredMs = nowMs;
                _hasPending = false;
                _pendingPayload = default;
                _trailingTimer?.Change(Timeout.Infinite, Timeout.Infinite);
                immediatePayload = payload;
                deliverNow = true;
            }
            else
            {
                _pendingPayload = payload;
                _hasPending = true;
                var remainingMs = Math.Max(10, intervalMs - (nowMs - _lastDeliveredMs));
                _trailingTimer ??= new Timer(OnTrailingTimerElapsed, null, Timeout.Infinite, Timeout.Infinite);
                _trailingTimer.Change(remainingMs, Timeout.Infinite);
            }
        }

        if (deliverNow && immediatePayload is not null)
        {
            _deliver(immediatePayload);
            return true;
        }

        return false;
    }

    public void FlushPending()
    {
        T? payload = default;
        var shouldDeliver = false;

        lock (_sync)
        {
            if (_disposed || !_hasPending)
            {
                return;
            }

            payload = _pendingPayload;
            _pendingPayload = default;
            _hasPending = false;
            _lastDeliveredMs = _nowMsProvider();
            _trailingTimer?.Change(Timeout.Infinite, Timeout.Infinite);
            shouldDeliver = payload is not null;
        }

        if (shouldDeliver && payload is not null)
        {
            _deliver(payload);
        }
    }

    private void OnTrailingTimerElapsed(object? state)
    {
        FlushPending();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _hasPending = false;
            _pendingPayload = default;
            _trailingTimer?.Dispose();
            _trailingTimer = null;
        }
    }
}
