using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Engine;

public sealed class SegmentLease
{
    public int ChunkIndex { get; init; }
    public long StartOffset { get; init; }
    public long EndOffset { get; internal set; }
    public long CurrentOffset { get; internal set; }
    public long BufferedOffset { get; internal set; }
    public ChunkState State { get; internal set; }
}

/// <summary>
/// Thread-safe byte-range coordinator supporting 1-32 concurrent workers and
/// dynamic work-stealing when a remaining segment exceeds 512 KB.
/// </summary>
public sealed class SegmentCoordinator : ISegmentCoordinator
{
    public const long MinWorkStealRemainingBytes = 524_288; // 512 KB

    private readonly object _sync = new();
    private readonly List<SegmentLease> _segments = [];
    private string _downloadId = string.Empty;
    private int _workStealCount;

    public int WorkStealCount
    {
        get
        {
            lock (_sync)
            {
                return _workStealCount;
            }
        }
    }

    public int ActiveWorkerCount
    {
        get
        {
            lock (_sync)
            {
                return _segments.Count(static s => s.State == ChunkState.Active);
            }
        }
    }

    public static IReadOnlyList<DownloadChunk> CreateInitialChunks(
        string downloadId,
        long totalBytes,
        int connectionCount,
        bool supportsRanges)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        var clampedConnections = Math.Clamp(connectionCount, 1, 48);
        var now = DateTimeOffset.UtcNow;

        if (!supportsRanges || totalBytes <= 0)
        {
            return
            [
                new DownloadChunk
                {
                    DownloadId = downloadId,
                    ChunkIndex = 0,
                    StartOffset = 0,
                    EndOffset = totalBytes > 0 ? totalBytes - 1 : -1,
                    CurrentOffset = 0,
                    State = ChunkState.Pending,
                    UpdatedAt = now
                }
            ];
        }

        var maxUsefulChunks = Math.Max(1L, totalBytes / MinWorkStealRemainingBytes);
        var chunkCount = (int)Math.Min(clampedConnections, maxUsefulChunks);
        var chunkSize = totalBytes / chunkCount;
        var chunks = new List<DownloadChunk>(chunkCount);

        long offset = 0;
        for (var i = 0; i < chunkCount; i++)
        {
            var end = i == chunkCount - 1 ? totalBytes - 1 : offset + chunkSize - 1;
            chunks.Add(new DownloadChunk
            {
                DownloadId = downloadId,
                ChunkIndex = i,
                StartOffset = offset,
                EndOffset = end,
                CurrentOffset = offset,
                State = ChunkState.Pending,
                UpdatedAt = now
            });
            offset = end + 1;
        }

        return chunks;
    }

    public void InitializeSegments(IReadOnlyList<DownloadChunk> initialChunks)
    {
        ArgumentNullException.ThrowIfNull(initialChunks);

        lock (_sync)
        {
            _segments.Clear();
            _workStealCount = 0;
            _downloadId = initialChunks.Count > 0 ? initialChunks[0].DownloadId : string.Empty;

            foreach (var chunk in initialChunks.OrderBy(static c => c.ChunkIndex))
            {
                var state = chunk.State == ChunkState.Active ? ChunkState.Pending : chunk.State;
                if (chunk.EndOffset >= 0 && chunk.CurrentOffset > chunk.EndOffset)
                {
                    state = ChunkState.Completed;
                }

                _segments.Add(new SegmentLease
                {
                    ChunkIndex = chunk.ChunkIndex,
                    StartOffset = chunk.StartOffset,
                    EndOffset = chunk.EndOffset,
                    CurrentOffset = chunk.CurrentOffset,
                    BufferedOffset = chunk.CurrentOffset,
                    State = state
                });
            }
        }
    }

    public bool TryAcquireNextSegment(out SegmentLease? lease)
    {
        lock (_sync)
        {
            var candidate = _segments.FirstOrDefault(static s => s.State is ChunkState.Pending or ChunkState.Failed);
            if (candidate is null)
            {
                lease = null;
                return false;
            }

            candidate.BufferedOffset = candidate.CurrentOffset;
            candidate.State = ChunkState.Active;
            lease = candidate;
            return true;
        }
    }

    public bool TryStealWork(out SegmentLease? stolenLease)
    {
        lock (_sync)
        {
            SegmentLease? victim = null;
            long largestRemaining = 0;

            foreach (var segment in _segments)
            {
                if (segment.State != ChunkState.Active || segment.EndOffset < 0)
                {
                    continue;
                }

                var remaining = segment.EndOffset - segment.BufferedOffset + 1;
                if (remaining > largestRemaining)
                {
                    largestRemaining = remaining;
                    victim = segment;
                }
            }

            if (victim is null || largestRemaining <= MinWorkStealRemainingBytes)
            {
                stolenLease = null;
                return false;
            }

            var splitEnd = victim.BufferedOffset + (largestRemaining / 2) - 1;
            var stolenStart = splitEnd + 1;
            var stolenEnd = victim.EndOffset;

            if (stolenStart > stolenEnd || splitEnd < victim.BufferedOffset)
            {
                stolenLease = null;
                return false;
            }

            victim.EndOffset = splitEnd;

            var nextIndex = _segments.Count == 0 ? 0 : _segments.Max(static s => s.ChunkIndex) + 1;
            stolenLease = new SegmentLease
            {
                ChunkIndex = nextIndex,
                StartOffset = stolenStart,
                EndOffset = stolenEnd,
                CurrentOffset = stolenStart,
                BufferedOffset = stolenStart,
                State = ChunkState.Active
            };

            _segments.Add(stolenLease);
            _workStealCount++;
            return true;
        }
    }

    public bool TryGetCurrentRange(int chunkIndex, out long currentOffset, out long endOffset)
    {
        lock (_sync)
        {
            var segment = FindSegment(chunkIndex);
            if (segment is null)
            {
                currentOffset = 0;
                endOffset = -1;
                return false;
            }

            currentOffset = segment.CurrentOffset;
            endOffset = segment.EndOffset;
            return true;
        }
    }

    public bool TryClaimBytes(
        int chunkIndex,
        int bytesRead,
        out int acceptedBytes,
        out long writeOffset,
        out bool reachedChunkEnd)
    {
        lock (_sync)
        {
            var segment = FindSegment(chunkIndex);
            if (segment is null || bytesRead <= 0)
            {
                acceptedBytes = 0;
                writeOffset = 0;
                reachedChunkEnd = true;
                return false;
            }

            if (segment.EndOffset >= 0)
            {
                var remaining = segment.EndOffset - segment.BufferedOffset + 1;
                if (remaining <= 0)
                {
                    acceptedBytes = 0;
                    writeOffset = segment.BufferedOffset;
                    reachedChunkEnd = true;
                    return false;
                }

                acceptedBytes = (int)Math.Min(bytesRead, remaining);
                writeOffset = segment.BufferedOffset;
                segment.BufferedOffset += acceptedBytes;
                reachedChunkEnd = segment.BufferedOffset > segment.EndOffset;
                return acceptedBytes > 0;
            }

            acceptedBytes = bytesRead;
            writeOffset = segment.BufferedOffset;
            segment.BufferedOffset += acceptedBytes;
            reachedChunkEnd = false;
            return true;
        }
    }

    public void MarkFlushed(int chunkIndex, long newCommittedOffset)
    {
        lock (_sync)
        {
            var segment = FindSegment(chunkIndex);
            if (segment is not null && newCommittedOffset > segment.CurrentOffset)
            {
                segment.CurrentOffset = newCommittedOffset;
            }
        }
    }

    public void ResetUnflushed(int chunkIndex)
    {
        lock (_sync)
        {
            var segment = FindSegment(chunkIndex);
            if (segment is not null)
            {
                segment.BufferedOffset = segment.CurrentOffset;
            }
        }
    }

    public void MarkCompleted(int chunkIndex)
    {
        lock (_sync)
        {
            var segment = FindSegment(chunkIndex);
            if (segment is null)
            {
                return;
            }

            if (segment.EndOffset >= 0)
            {
                segment.CurrentOffset = Math.Min(segment.CurrentOffset, segment.EndOffset + 1);
                segment.BufferedOffset = segment.CurrentOffset;
            }

            segment.State = ChunkState.Completed;
        }
    }

    public void MarkFailed(int chunkIndex)
    {
        lock (_sync)
        {
            var segment = FindSegment(chunkIndex);
            if (segment is null)
            {
                return;
            }

            segment.BufferedOffset = segment.CurrentOffset;
            segment.State = ChunkState.Failed;
        }
    }

    public void ReleaseToPending(int chunkIndex)
    {
        lock (_sync)
        {
            var segment = FindSegment(chunkIndex);
            if (segment is null || segment.State == ChunkState.Completed)
            {
                return;
            }

            segment.BufferedOffset = segment.CurrentOffset;
            segment.State = ChunkState.Pending;
        }
    }

    public void RequeueActiveAsPending()
    {
        lock (_sync)
        {
            foreach (var segment in _segments)
            {
                if (segment.State == ChunkState.Active)
                {
                    segment.BufferedOffset = segment.CurrentOffset;
                    segment.State = ChunkState.Pending;
                }
            }
        }
    }

    public long GetDownloadedBytes()
    {
        lock (_sync)
        {
            long sum = 0;
            foreach (var segment in _segments)
            {
                var written = Math.Max(0L, segment.CurrentOffset - segment.StartOffset);
                if (segment.EndOffset >= 0)
                {
                    var maxLen = segment.EndOffset - segment.StartOffset + 1;
                    written = Math.Min(written, maxLen);
                }

                sum += written;
            }

            return sum;
        }
    }

    public bool AreAllCompleted()
    {
        lock (_sync)
        {
            return _segments.Count > 0 && _segments.All(static s => s.State == ChunkState.Completed);
        }
    }

    public IReadOnlyList<DownloadChunk> GetSnapshot()
    {
        lock (_sync)
        {
            var now = DateTimeOffset.UtcNow;
            return _segments
                .OrderBy(static s => s.ChunkIndex)
                .Select(s => new DownloadChunk
                {
                    DownloadId = _downloadId,
                    ChunkIndex = s.ChunkIndex,
                    StartOffset = s.StartOffset,
                    EndOffset = s.EndOffset,
                    CurrentOffset = s.CurrentOffset,
                    State = s.State,
                    UpdatedAt = now
                })
                .ToList();
        }
    }

    private SegmentLease? FindSegment(int chunkIndex)
    {
        for (var i = 0; i < _segments.Count; i++)
        {
            if (_segments[i].ChunkIndex == chunkIndex)
            {
                return _segments[i];
            }
        }

        return null;
    }
}
