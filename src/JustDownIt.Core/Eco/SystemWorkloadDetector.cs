using System.Diagnostics;
using System.Runtime.InteropServices;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Eco;

public sealed record SystemWorkloadSnapshot(
    bool IsFullscreenOrGameActive,
    double CpuUsagePercent,
    bool IsHeavyForegroundApp);

public interface ISystemWorkloadDetector
{
    SystemWorkloadSnapshot GetCurrentWorkload();
}

/// <summary>
/// Lightweight, zero-dependency Windows workload & fullscreen/game detector using
/// SHQueryUserNotificationState, GetSystemTimes, and foreground process inspection.
/// Samples are cached briefly (2s) so polling stays near-0% CPU.
/// </summary>
public sealed partial class Win32SystemWorkloadDetector : ISystemWorkloadDetector
{
    private const long CacheTtlMs = 2_000;
    private const double HeavyCpuThresholdPercent = 60.0;

    private static readonly HashSet<string> HeavyProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "blender", "afterfx", "premiere", "adobe premiere pro", "resolve", "obs64", "obs32",
        "handbrake", "ffmpeg", "unrealEditor", "unity", "cs2", "valorant-win64-shipping",
        "league of legends", "dota2", "genshinimpact", "cyberpunk2077", "eldenring",
        "gta5", "r5apex", "fortniteclient-win64-shipping", "minecraft.windows", "javaw"
    };

    private readonly object _sync = new();
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasCpuBaseline;
    private long _lastSampleTick;
    private SystemWorkloadSnapshot _cachedSnapshot = new(false, 0.0, false);

    public SystemWorkloadSnapshot GetCurrentWorkload()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new SystemWorkloadSnapshot(false, 0.0, false);
        }

        lock (_sync)
        {
            var now = Environment.TickCount64;
            if (_lastSampleTick != 0 && now - _lastSampleTick < CacheTtlMs)
            {
                return _cachedSnapshot;
            }

            var isFullscreenGame = QueryFullscreenOrGameState();
            var cpuPercent = SampleSystemCpuPercent_NoLock();
            var isHeavyApp = cpuPercent >= HeavyCpuThresholdPercent || IsForegroundHeavyProcess();

            _cachedSnapshot = new SystemWorkloadSnapshot(isFullscreenGame, cpuPercent, isHeavyApp);
            _lastSampleTick = now;
            return _cachedSnapshot;
        }
    }

    public static DownloadPerformanceMode ResolveEffectiveMode(
        DownloadPerformanceMode configuredMode,
        bool isBackgroundMode,
        PowerProfile powerProfile,
        SystemWorkloadSnapshot workload,
        long fileTotalBytes = -1,
        int queuedCount = 0)
    {
        if (configuredMode != DownloadPerformanceMode.Auto)
        {
            return configuredMode;
        }

        // Auto -> Eco when app is minimized/background, on battery, or a game/heavy app is running.
        if (isBackgroundMode ||
            powerProfile != PowerProfile.AcPower ||
            workload.IsFullscreenOrGameActive ||
            workload.IsHeavyForegroundApp ||
            workload.CpuUsagePercent >= HeavyCpuThresholdPercent)
        {
            return DownloadPerformanceMode.Eco;
        }

        // Auto -> Heavy 24/7 when a large multi-file queue is running unattended.
        if (queuedCount >= 10)
        {
            return DownloadPerformanceMode.Heavy24x7;
        }

        // Auto -> Turbo only for large files (>= 64 MB) while foreground & PC is mostly idle.
        if (fileTotalBytes >= 64L * 1024 * 1024 && workload.CpuUsagePercent < 40.0)
        {
            return DownloadPerformanceMode.Turbo;
        }

        // Auto -> Balance for normal browsing and small/medium files.
        return DownloadPerformanceMode.Balance;
    }

    private static bool QueryFullscreenOrGameState()
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0)
            {
                // 2 = QUNS_BUSY, 3 = QUNS_RUNNING_D3D_FULL_SCREEN, 4 = QUNS_PRESENTATION_MODE
                return state is 2 or 3 or 4;
            }
        }
        catch (Exception)
        {
            // Ignore shell state errors cleanly.
        }

        return false;
    }

    private double SampleSystemCpuPercent_NoLock()
    {
        try
        {
            if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            {
                return _cachedSnapshot.CpuUsagePercent;
            }

            var idle = ToUInt64(idleFt);
            var kernel = ToUInt64(kernelFt);
            var user = ToUInt64(userFt);

            if (!_hasCpuBaseline)
            {
                _prevIdle = idle;
                _prevKernel = kernel;
                _prevUser = user;
                _hasCpuBaseline = true;
                return 0.0;
            }

            var idleDelta = idle >= _prevIdle ? idle - _prevIdle : 0UL;
            var kernelDelta = kernel >= _prevKernel ? kernel - _prevKernel : 0UL;
            var userDelta = user >= _prevUser ? user - _prevUser : 0UL;

            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;

            var total = kernelDelta + userDelta;
            if (total == 0)
            {
                return 0.0;
            }

            var busy = total > idleDelta ? total - idleDelta : 0UL;
            return Math.Clamp((busy * 100.0) / total, 0.0, 100.0);
        }
        catch (Exception)
        {
            return 0.0;
        }
    }

    private static bool IsForegroundHeavyProcess()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == nint.Zero)
            {
                return false;
            }

            _ = GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0 || pid == (uint)Environment.ProcessId)
            {
                return false;
            }

            using var proc = Process.GetProcessById((int)pid);
            return !string.IsNullOrWhiteSpace(proc.ProcessName) &&
                   HeavyProcessNames.Contains(proc.ProcessName);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static ulong ToUInt64(FileTimeNative ft) => ((ulong)ft.DwHighDateTime << 32) | ft.DwLowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTimeNative
    {
        public uint DwLowDateTime;
        public uint DwHighDateTime;
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHQueryUserNotificationState(out int pquns);

    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(
        out FileTimeNative lpIdleTime,
        out FileTimeNative lpKernelTime,
        out FileTimeNative lpUserTime);

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);
}
