using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using JustDownIt.Desktop.Interop;

namespace JustDownIt.Desktop.Controls;

/// <summary>
/// Frameless per-pixel alpha window base (modeled after EzCompany's EzFluentWindow)
/// preserving taskbar bounds on maximize via WM_GETMINMAXINFO and supporting WindowTransparencyHelper.
/// </summary>
public partial class AppFluentWindow : Window
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const uint MonitorDefaultToNearest = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointNative PtReserved;
        public PointNative PtMaxSize;
        public PointNative PtMaxPosition;
        public PointNative PtMinTrackSize;
        public PointNative PtMaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoNative
    {
        public int CbSize;
        public RectNative RcMonitor;
        public RectNative RcWork;
        public uint DwFlags;
    }

    private HwndSource? _hwndSource;

    public AppFluentWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Background = Brushes.Transparent;
        BorderThickness = new Thickness(1);
        SetResourceReference(ForegroundProperty, "App.TextPrimary");
        SetResourceReference(BorderBrushProperty, "App.CardBorder");
        WindowTransparencyHelper.EnsurePerPixelChrome(this);
    }

    public bool ExtendsContentIntoTitleBar { get; set; } = true;
    public Wpf.Ui.Controls.WindowBackdropType WindowBackdropType { get; set; } = Wpf.Ui.Controls.WindowBackdropType.None;

    protected virtual void EnsureWindowChromeApplied() =>
        WindowTransparencyHelper.EnsurePerPixelChrome(this);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        _hwndSource = HwndSource.FromHwnd(hwnd);
        _hwndSource?.AddHook(WndProcHook);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
        EnsureWindowChromeApplied();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProcHook);
            _hwndSource = null;
        }

        base.OnClosed(e);
    }

    private nint WndProcHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == WmGetMinMaxInfo && lParam != nint.Zero)
        {
            ApplyWorkAreaMaxBounds(hwnd, lParam);
            handled = true;
        }

        return nint.Zero;
    }

    private unsafe void ApplyWorkAreaMaxBounds(nint hwnd, nint lParam)
    {
        var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == nint.Zero)
        {
            return;
        }

        var info = new MonitorInfoNative { CbSize = sizeof(MonitorInfoNative) };
        if (!GetMonitorInfoW(monitor, &info))
        {
            return;
        }

        var mmi = (MinMaxInfo*)lParam;
        var rcWork = info.RcWork;
        var rcMon = info.RcMonitor;

        mmi->PtMaxPosition.X = Math.Abs(rcWork.Left - rcMon.Left);
        mmi->PtMaxPosition.Y = Math.Abs(rcWork.Top - rcMon.Top);
        mmi->PtMaxSize.X = Math.Abs(rcWork.Right - rcWork.Left);
        mmi->PtMaxSize.Y = Math.Abs(rcWork.Bottom - rcWork.Top);

        var dpi = VisualTreeHelper.GetDpi(this);
        if (MinWidth > 0 && !double.IsInfinity(MinWidth))
        {
            mmi->PtMinTrackSize.X = Math.Min(mmi->PtMaxSize.X, (int)Math.Ceiling(MinWidth * dpi.DpiScaleX));
        }

        if (MinHeight > 0 && !double.IsInfinity(MinHeight))
        {
            mmi->PtMinTrackSize.Y = Math.Min(mmi->PtMaxSize.Y, (int)Math.Ceiling(MinHeight * dpi.DpiScaleY));
        }
    }

    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetMonitorInfoW(nint hMonitor, MonitorInfoNative* lpmi);
}
