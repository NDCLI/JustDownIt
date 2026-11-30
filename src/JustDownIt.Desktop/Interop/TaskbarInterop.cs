using System.Runtime.InteropServices;
using System.Windows;

namespace JustDownIt.Desktop.Interop;

/// <summary>
/// Queries Windows Taskbar position, edge, auto-hide state, monitor DPI,
/// and fullscreen notification state safely across Windows 10 and Windows 11.
/// </summary>
public static partial class TaskbarInterop
{
    private const uint AbmGetState = 0x00000004;
    private const uint AbmGetTaskbarPos = 0x00000005;
    private const uint AbsAutoHide = 0x00000001;
    private const uint MonitorDefaultToNearest = 2;
    private const int MdtEffectiveDpi = 0;

    // QUERY_USER_NOTIFICATION_STATE values that indicate fullscreen/exclusive mode.
    private const int QunsBusy = 2;
    private const int QunsRunningD3dFullScreen = 3;
    private const int QunsPresentationMode = 4;

    public static bool IsFullscreenAppActive()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        try
        {
            var hr = SHQueryUserNotificationState(out var state);
            if (hr == 0)
            {
                return state is QunsBusy or QunsRunningD3dFullScreen or QunsPresentationMode;
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            // Ignore safely.
        }

        return false;
    }

    public static unsafe TaskbarInfo GetTaskbarInfo()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var data = new AppBarData
                {
                    cbSize = (uint)sizeof(AppBarData)
                };

                if (SHAppBarMessage(AbmGetTaskbarPos, ref data) != 0)
                {
                    var stateData = new AppBarData { cbSize = (uint)sizeof(AppBarData) };
                    var stateFlags = (uint)SHAppBarMessage(AbmGetState, ref stateData);
                    var isAutoHide = (stateFlags & AbsAutoHide) != 0;

                    var taskbarRect = new RectPx(data.rc.Left, data.rc.Top, data.rc.Right, data.rc.Bottom);
                    var monitorRect = taskbarRect;
                    var workRect = taskbarRect;
                    var dpiX = 1.0;
                    var dpiY = 1.0;

                    var hMonitor = MonitorFromRect(ref data.rc, MonitorDefaultToNearest);
                    if (hMonitor != nint.Zero)
                    {
                        var mi = new MonitorInfo { cbSize = (uint)sizeof(MonitorInfo) };
                        if (GetMonitorInfoW(hMonitor, ref mi))
                        {
                            monitorRect = new RectPx(mi.rcMonitor.Left, mi.rcMonitor.Top, mi.rcMonitor.Right, mi.rcMonitor.Bottom);
                            workRect = new RectPx(mi.rcWork.Left, mi.rcWork.Top, mi.rcWork.Right, mi.rcWork.Bottom);
                        }

                        if (GetDpiForMonitor(hMonitor, MdtEffectiveDpi, out var dx, out var dy) == 0 && dx > 0 && dy > 0)
                        {
                            dpiX = dx / 96.0;
                            dpiY = dy / 96.0;
                        }
                    }

                    var edge = data.uEdge switch
                    {
                        0 => TaskbarEdge.Left,
                        1 => TaskbarEdge.Top,
                        2 => TaskbarEdge.Right,
                        _ => TaskbarEdge.Bottom
                    };

                    return new TaskbarInfo(edge, taskbarRect, monitorRect, workRect, isAutoHide, dpiX, dpiY);
                }
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
            {
                // Fallback below.
            }
        }

        var w = (int)SystemParameters.PrimaryScreenWidth;
        var h = (int)SystemParameters.PrimaryScreenHeight;
        var wa = SystemParameters.WorkArea;
        return new TaskbarInfo(
            TaskbarEdge.Bottom,
            new RectPx(0, h - 40, w, h),
            new RectPx(0, 0, w, h),
            new RectPx((int)wa.Left, (int)wa.Top, (int)wa.Right, (int)wa.Bottom),
            false,
            1.0,
            1.0);
    }

    [LibraryImport("shell32.dll", SetLastError = true)]
    private static partial nuint SHAppBarMessage(uint dwMessage, ref AppBarData pData);

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int pquns);

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromRect(ref Win32Rect lprc, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfoW(nint hMonitor, ref MonitorInfo lpmi);

    [LibraryImport("shcore.dll")]
    private static partial int GetDpiForMonitor(nint hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AppBarData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public Win32Rect rc;
        public nint lParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint cbSize;
        public Win32Rect rcMonitor;
        public Win32Rect rcWork;
        public uint dwFlags;
    }
}
