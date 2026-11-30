using System.Runtime.InteropServices;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using Microsoft.Win32;

namespace JustDownIt.Core.Eco;

public sealed partial class Win32PowerStatusProvider : ISystemPowerStatusProvider
{
    private readonly bool _subscribed;
    private int _disposed;

    public Win32PowerStatusProvider()
    {
        if (OperatingSystem.IsWindows())
        {
            SystemEvents.PowerModeChanged += OnSystemPowerModeChanged;
            _subscribed = true;
        }
    }

    public event EventHandler? PowerModeChanged;

    public SystemPowerSnapshot GetPowerStatus()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SystemPowerSnapshot(true, false, 100, false);
        }

        try
        {
            if (GetSystemPowerStatus(out var status))
            {
                var isOnAc = status.ACLineStatus != 0; // 0 = Offline (Battery), 1 = Online (AC), 255 = Unknown (treat as AC)
                var hasBattery = (status.BatteryFlag & 128) == 0 && status.BatteryFlag != 255;
                var isBatterySaver = status.SystemStatusFlag == 1;
                return new SystemPowerSnapshot(isOnAc, isBatterySaver, status.BatteryLifePercent, hasBattery);
            }
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
        {
            // Graceful fallback on restricted environments.
        }

        return new SystemPowerSnapshot(true, false, 100, false);
    }

    private void OnSystemPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            PowerModeChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0 && _subscribed && OperatingSystem.IsWindows())
        {
            SystemEvents.PowerModeChanged -= OnSystemPowerModeChanged;
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }
}
