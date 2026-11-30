using JustDownIt.Desktop.Interop;
using Xunit;

namespace JustDownIt.Tests.Milestone3;

public sealed class Win32CompatibilityTests
{
    [Fact]
    public void TaskbarInterop_QueriesSafelyOnCurrentWindowsHost()
    {
        var info = TaskbarInterop.GetTaskbarInfo();
        Assert.True(info.DpiScaleX > 0);
        Assert.True(info.DpiScaleY > 0);
        Assert.True(info.MonitorRectPx.Right > info.MonitorRectPx.Left);
        Assert.True(info.MonitorRectPx.Bottom > info.MonitorRectPx.Top);

        _ = TaskbarInterop.IsFullscreenAppActive();
        Win32WindowHelper.ApplyToolWindowNoActivate(nint.Zero);
    }
}
