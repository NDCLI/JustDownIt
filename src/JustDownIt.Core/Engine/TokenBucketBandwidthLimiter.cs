using System.Collections.Concurrent;
using System.Diagnostics;
using JustDownIt.Core.Abstractions;

namespace JustDownIt.Core.Engine;

/// <summary>
/// Thread-safe hierarchical Token Bucket rate limiter supporting global and per-download limits.
/// </summary>
public sealed class TokenBucketBandwidthLimiter : IBandwidthLimiter
{
    private readonly BucketState _globalBucket = new();
    private readonly ConcurrentDictionary<string, BucketState> _downloadBuckets = new(StringComparer.Ordinal);

    public long GlobalLimitBytesPerSecond
    {
        get => _globalBucket.RateBytesPerSecond;
        set => _globalBucket.SetRate(value);
    }

    public void SetDownloadLimit(string downloadId, long bytesPerSecond)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        if (bytesPerSecond <= 0)
        {
            _downloadBuckets.TryRemove(downloadId, out _);
            return;
        }

        var bucket = _downloadBuckets.GetOrAdd(downloadId, static _ => new BucketState());
        bucket.SetRate(bytesPerSecond);
    }

    public void RemoveDownloadLimit(string downloadId)
    {
        if (!string.IsNullOrWhiteSpace(downloadId))
        {
            _downloadBuckets.TryRemove(downloadId, out _);
        }
    }

    public ValueTask ThrottleAsync(string downloadId, int byteCount, CancellationToken ct)
    {
        if (byteCount <= 0 || (_globalBucket.RateBytesPerSecond <= 0 && _downloadBuckets.IsEmpty))
        {
            return ValueTask.CompletedTask;
        }

        return ThrottleSlowAsync(downloadId, byteCount, ct);
    }

    private async ValueTask ThrottleSlowAsync(string downloadId, int byteCount, CancellationToken ct)
    {
        var globalDelay = _globalBucket.ConsumeAndGetDelayMs(byteCount);
        if (globalDelay > 0)
        {
            await Task.Delay(globalDelay, ct).ConfigureAwait(false);
        }

        if (_downloadBuckets.TryGetValue(downloadId, out var perDownload))
        {
            var itemDelay = perDownload.ConsumeAndGetDelayMs(byteCount);
            if (itemDelay > 0)
            {
                await Task.Delay(itemDelay, ct).ConfigureAwait(false);
            }
        }
    }

    private sealed class BucketState
    {
        private readonly object _lock = new();
        private long _rateBytesPerSecond;
        private double _tokens;
        private long _lastTimestamp = Stopwatch.GetTimestamp();

        public long RateBytesPerSecond => Volatile.Read(ref _rateBytesPerSecond);

        public void SetRate(long rateBytesPerSecond)
        {
            lock (_lock)
            {
                _rateBytesPerSecond = Math.Max(0, rateBytesPerSecond);
                _tokens = _rateBytesPerSecond;
                _lastTimestamp = Stopwatch.GetTimestamp();
            }
        }

        public int ConsumeAndGetDelayMs(int bytes)
        {
            lock (_lock)
            {
                var rate = _rateBytesPerSecond;
                if (rate <= 0)
                {
                    return 0;
                }

                var now = Stopwatch.GetTimestamp();
                var elapsedSeconds = Stopwatch.GetElapsedTime(_lastTimestamp, now).TotalSeconds;
                _lastTimestamp = now;

                var maxBurst = Math.Max(rate * 0.5, 65_536);
                _tokens = Math.Min(maxBurst, _tokens + (elapsedSeconds * rate));
                _tokens -= bytes;

                if (_tokens >= 0)
                {
                    return 0;
                }

                var deficit = -_tokens;
                var delayMs = (int)Math.Ceiling((deficit / rate) * 1000.0);
                return Math.Clamp(delayMs, 1, 2000);
            }
        }
    }
}
