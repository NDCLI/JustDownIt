using JustDownIt.Desktop.Interop;
using Xunit;

namespace JustDownIt.Tests.Milestone3;

public sealed class TaskbarMiniWidgetGeometryTests
{
    private const double WidgetW = 204.0;
    private const double WidgetH = 38.0;

    [Theory]
    [InlineData(TaskbarEdge.Bottom, 1.0, false)]
    [InlineData(TaskbarEdge.Top, 1.0, false)]
    [InlineData(TaskbarEdge.Left, 1.25, false)]
    [InlineData(TaskbarEdge.Right, 1.5, false)]
    [InlineData(TaskbarEdge.Bottom, 2.0, true)]
    [InlineData(TaskbarEdge.Top, 1.25, true)]
    [InlineData(TaskbarEdge.Left, 1.0, true)]
    [InlineData(TaskbarEdge.Right, 2.0, true)]
    public void CalculatePositionDip_HandlesAllFourEdgesAutoHideAndDpi(
        TaskbarEdge edge,
        double dpiScale,
        bool isAutoHide)
    {
        var monW = (int)(1920 * dpiScale);
        var monH = (int)(1080 * dpiScale);
        var barSize = (int)(48 * dpiScale);

        var monitorRect = new RectPx(0, 0, monW, monH);
        var taskbarRect = edge switch
        {
            TaskbarEdge.Top => new RectPx(0, 0, monW, barSize),
            TaskbarEdge.Left => new RectPx(0, 0, barSize, monH),
            TaskbarEdge.Right => new RectPx(monW - barSize, 0, monW, monH),
            _ => new RectPx(0, monH - barSize, monW, monH)
        };

        var info = new TaskbarInfo(edge, taskbarRect, monitorRect, monitorRect, isAutoHide, dpiScale, dpiScale);
        var pos = TaskbarMiniWidgetGeometry.CalculatePositionDip(info, WidgetW, WidgetH);

        Assert.InRange(pos.Left, 0.0, 1920.0 - WidgetW);
        Assert.InRange(pos.Top, 0.0, 1080.0 - WidgetH);

        if (!isAutoHide)
        {
            switch (edge)
            {
                case TaskbarEdge.Bottom:
                    Assert.Equal(1080.0 - 48.0 - WidgetH - 6.0, pos.Top, precision: 2);
                    break;
                case TaskbarEdge.Top:
                    Assert.Equal(48.0 + 6.0, pos.Top, precision: 2);
                    break;
                case TaskbarEdge.Left:
                    Assert.Equal(48.0 + 6.0, pos.Left, precision: 2);
                    break;
                case TaskbarEdge.Right:
                    Assert.Equal(1920.0 - 48.0 - WidgetW - 6.0, pos.Left, precision: 2);
                    break;
            }
        }
    }
}
