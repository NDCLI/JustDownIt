using System.Collections.Generic;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using Xunit;

namespace JustDownIt.Tests.Milestone1;

public sealed class SegmentCoordinatorTests
{
    [Fact]
    public void CreateInitialChunks_ClampsTo32AndFallsBackWhenRangesUnsupported()
    {
        var chunks48 = SegmentCoordinator.CreateInitialChunks("dl", 64L * 1024 * 1024, 64, supportsRanges: true);
        Assert.Equal(48, chunks48.Count);
        Assert.Equal(0, chunks48[0].StartOffset);
        Assert.Equal((64L * 1024 * 1024) - 1, chunks48[^1].EndOffset);

        var single = SegmentCoordinator.CreateInitialChunks("dl", 10L * 1024 * 1024, 16, supportsRanges: false);
        Assert.Single(single);
        Assert.Equal(0, single[0].StartOffset);
        Assert.Equal((10L * 1024 * 1024) - 1, single[0].EndOffset);
    }

    [Fact]
    public void TryStealWork_BisectsLargestActiveSegmentAbove512KB()
    {
        var coordinator = new SegmentCoordinator();
        var chunks = SegmentCoordinator.CreateInitialChunks("dl", 4L * 1024 * 1024, 2, supportsRanges: true);
        coordinator.InitializeSegments(chunks);

        Assert.True(coordinator.TryAcquireNextSegment(out var first));
        Assert.True(coordinator.TryAcquireNextSegment(out var second));
        Assert.NotNull(first);
        Assert.NotNull(second);

        // Second worker finishes immediately.
        coordinator.MarkFlushed(second.ChunkIndex, second.EndOffset + 1);
        coordinator.MarkCompleted(second.ChunkIndex);

        // Worker 2 steals half of Worker 1's remaining ~2 MB range.
        Assert.True(coordinator.TryStealWork(out var stolen));
        Assert.NotNull(stolen);
        Assert.Equal(1, coordinator.WorkStealCount);
        Assert.Equal(first.EndOffset + 1, stolen.StartOffset);
        Assert.Equal(2L * 1024 * 1024 - 1, stolen.EndOffset);

        // Verify contiguous non-overlapping coverage of [0, 4MB - 1].
        var snapshot = coordinator.GetSnapshot();
        var covered = new List<(long Start, long End)>();
        foreach (var s in snapshot)
        {
            covered.Add((s.StartOffset, s.EndOffset));
        }

        covered.Sort(static (a, b) => a.Start.CompareTo(b.Start));
        Assert.Equal(0, covered[0].Start);
        for (var i = 1; i < covered.Count; i++)
        {
            Assert.Equal(covered[i - 1].End + 1, covered[i].Start);
        }

        Assert.Equal((4L * 1024 * 1024) - 1, covered[^1].End);
    }

    [Fact]
    public void TryStealWork_DoesNotStealAtOrBelow512KBThreshold()
    {
        var coordinator = new SegmentCoordinator();
        var chunks = new[]
        {
            new DownloadChunk
            {
                DownloadId = "dl",
                ChunkIndex = 0,
                StartOffset = 0,
                EndOffset = SegmentCoordinator.MinWorkStealRemainingBytes - 1,
                CurrentOffset = 0,
                State = ChunkState.Pending
            }
        };

        coordinator.InitializeSegments(chunks);
        Assert.True(coordinator.TryAcquireNextSegment(out _));
        Assert.False(coordinator.TryStealWork(out var stolen));
        Assert.Null(stolen);
    }
}
