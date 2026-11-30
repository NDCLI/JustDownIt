using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Engine;
using Xunit;

namespace JustDownIt.Tests.Milestone1;

public sealed class BandwidthLimiterTests
{
    [Fact]
    public async Task ThrottleAsync_EnforcesPerDownloadRateLimit()
    {
        var limiter = new TokenBucketBandwidthLimiter();
        limiter.SetDownloadLimit("dl-rate", 256 * 1024); // 256 KB/s (initial burst = 128 KB)

        var sw = Stopwatch.StartNew();
        // Consume 512 KB across 8 x 64 KB chunks; with 128 KB burst, remaining 384 KB @ 256 KB/s takes ~1.5s.
        for (var i = 0; i < 8; i++)
        {
            await limiter.ThrottleAsync("dl-rate", 64 * 1024, CancellationToken.None);
        }

        sw.Stop();
        Assert.True(sw.Elapsed.TotalMilliseconds >= 900, $"Expected >= 900ms throttling, got {sw.Elapsed.TotalMilliseconds}ms");
    }
}
