using System.Collections.Generic;
using JustDownIt.Desktop.Services;
using Xunit;

namespace JustDownIt.Tests.Milestone3;

public sealed class UiThrottleDispatcherTests
{
    [Fact]
    public void TrySubmit_EnforcesAc300MsAndDc1000MsIntervalsWithTrailingDelivery()
    {
        long virtualNowMs = 1000;
        var intervalMs = 300;
        var delivered = new List<int>();

        using var dispatcher = new UiThrottleDispatcher<int>(
            () => intervalMs,
            v => delivered.Add(v),
            () => virtualNowMs);

        Assert.True(dispatcher.TrySubmit(1));
        Assert.Single(delivered);
        Assert.Equal(1, delivered[0]);

        // Burst within 300ms AC window -> throttled, latest stored as trailing.
        virtualNowMs = 1100;
        Assert.False(dispatcher.TrySubmit(2));
        virtualNowMs = 1250;
        Assert.False(dispatcher.TrySubmit(3));
        Assert.Single(delivered);

        // Flush pending delivers latest burst item (3).
        dispatcher.FlushPending();
        Assert.Equal([1, 3], delivered);

        // Switch to DC (1000 ms)
        intervalMs = 1000;
        virtualNowMs = 1700; // only 450ms since last delivery at 1250
        Assert.False(dispatcher.TrySubmit(4));

        virtualNowMs = 2300; // >= 1000ms since 1250
        Assert.True(dispatcher.TrySubmit(5));
        Assert.Equal([1, 3, 5], delivered);
    }
}
