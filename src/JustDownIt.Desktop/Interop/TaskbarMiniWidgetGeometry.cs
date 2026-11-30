namespace JustDownIt.Desktop.Interop;

public enum TaskbarEdge
{
    Left = 0,
    Top = 1,
    Right = 2,
    Bottom = 3
}

public sealed record RectPx(int Left, int Top, int Right, int Bottom);

public sealed record TaskbarInfo(
    TaskbarEdge Edge,
    RectPx TaskbarRectPx,
    RectPx MonitorRectPx,
    RectPx WorkAreaRectPx,
    bool IsAutoHide,
    double DpiScaleX,
    double DpiScaleY);

public sealed record WidgetPositionDip(double Left, double Top);

/// <summary>
/// Pure, Per-Monitor V2 DPI-aware geometry calculator anchoring the Taskbar Mini-Widget
/// across all 4 Windows Taskbar docking edges (Bottom, Top, Left, Right) and Auto-Hide mode.
/// </summary>
public static class TaskbarMiniWidgetGeometry
{
    public static WidgetPositionDip CalculatePositionDip(
        TaskbarInfo info,
        double widgetWidthDip,
        double widgetHeightDip,
        double trayReserveDip = 180.0,
        double marginDip = 6.0)
    {
        ArgumentNullException.ThrowIfNull(info);

        var dpiX = info.DpiScaleX > 0 ? info.DpiScaleX : 1.0;
        var dpiY = info.DpiScaleY > 0 ? info.DpiScaleY : 1.0;

        var monLeft = info.MonitorRectPx.Left / dpiX;
        var monTop = info.MonitorRectPx.Top / dpiY;
        var monRight = info.MonitorRectPx.Right / dpiX;
        var monBottom = info.MonitorRectPx.Bottom / dpiY;

        var tbLeft = info.TaskbarRectPx.Left / dpiX;
        var tbTop = info.TaskbarRectPx.Top / dpiY;
        var tbRight = info.TaskbarRectPx.Right / dpiX;
        var tbBottom = info.TaskbarRectPx.Bottom / dpiY;

        double left;
        double top;

        switch (info.Edge)
        {
            case TaskbarEdge.Top:
                left = tbRight - trayReserveDip - widgetWidthDip;
                top = info.IsAutoHide ? monTop + marginDip : tbBottom + marginDip;
                break;

            case TaskbarEdge.Left:
                left = info.IsAutoHide ? monLeft + marginDip : tbRight + marginDip;
                top = tbBottom - trayReserveDip - widgetHeightDip;
                break;

            case TaskbarEdge.Right:
                left = info.IsAutoHide ? monRight - widgetWidthDip - marginDip : tbLeft - widgetWidthDip - marginDip;
                top = tbBottom - trayReserveDip - widgetHeightDip;
                break;

            case TaskbarEdge.Bottom:
            default:
                left = tbRight - trayReserveDip - widgetWidthDip;
                top = info.IsAutoHide ? monBottom - widgetHeightDip - marginDip : tbTop - widgetHeightDip - marginDip;
                break;
        }

        var minLeft = monLeft + marginDip;
        var maxLeft = Math.Max(minLeft, monRight - widgetWidthDip - marginDip);
        var minTop = monTop + marginDip;
        var maxTop = Math.Max(minTop, monBottom - widgetHeightDip - marginDip);

        return new WidgetPositionDip(
            Math.Clamp(left, minLeft, maxLeft),
            Math.Clamp(top, minTop, maxTop));
    }
}
