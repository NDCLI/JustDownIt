using System.Runtime.InteropServices;
using JustDownIt.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Eco;

/// <summary>
/// Controls Windows Efficiency Mode (EcoQoS) via <c>SetProcessInformation(ProcessPowerThrottling)</c>.
/// Wrapped in OS-version and exception guards for safe execution across Windows 10 (19041+) and Windows 11.
/// </summary>
public sealed partial class Win32EcoQoSController : IEcoQoSController
{
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    private readonly ILogger<Win32EcoQoSController> _logger;
    private readonly object _sync = new();
    private bool _isEcoModeEnabled;

    public Win32EcoQoSController(ILogger<Win32EcoQoSController> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        IsSupported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763);
    }

    public bool IsSupported { get; }

    public bool IsEcoModeEnabled
    {
        get
        {
            lock (_sync)
            {
                return _isEcoModeEnabled;
            }
        }
    }

    public unsafe bool SetEcoMode(bool enable)
    {
        lock (_sync)
        {
            if (!IsSupported)
            {
                return false;
            }

            if (_isEcoModeEnabled == enable)
            {
                return true;
            }

            try
            {
                var state = new ProcessPowerThrottlingState
                {
                    Version = ProcessPowerThrottlingCurrentVersion,
                    ControlMask = ProcessPowerThrottlingExecutionSpeed,
                    StateMask = enable ? ProcessPowerThrottlingExecutionSpeed : 0u
                };

                var size = (uint)sizeof(ProcessPowerThrottlingState);
                var result = SetProcessInformation(
                    GetCurrentProcess(),
                    ProcessPowerThrottling,
                    &state,
                    size);

                if (result)
                {
                    _isEcoModeEnabled = enable;
                    return true;
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(
                        "SetProcessInformation(ProcessPowerThrottling={Enable}) returned false (Win32Error={Error}).",
                        enable,
                        Marshal.GetLastWin32Error());
                }

                return false;
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or PlatformNotSupportedException)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "EcoQoS SetProcessInformation not supported on this host.");
                }

                return false;
            }
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetProcessInformation(
        nint hProcess,
        int processInformationClass,
        void* processInformation,
        uint processInformationSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }
}
