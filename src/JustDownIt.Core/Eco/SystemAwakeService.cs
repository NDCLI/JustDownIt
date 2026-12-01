using System.Runtime.InteropServices;

namespace JustDownIt.Core.Eco;

public interface ISystemAwakeService : IDisposable
{
    bool IsKeepingSystemAwake { get; }
    void SetKeepingAwake(bool keepAwake);
}

/// <summary>
/// Prevents Windows from entering unattended Sleep/Modern Standby while active downloads run
/// (ES_SYSTEM_REQUIRED allows the display to turn off normally while keeping CPU & network alive).
/// </summary>
public sealed partial class Win32SystemAwakeService : ISystemAwakeService
{
    private const uint EsContinuous = 0x80000000;
    private const uint EsSystemRequired = 0x00000001;

    private readonly Action<bool>? _overrideInvoker;
    private readonly object _sync = new();
    private bool _isKeepingAwake;
    private int _disposed;

    public Win32SystemAwakeService()
    {
    }

    internal Win32SystemAwakeService(Action<bool> overrideInvoker)
    {
        _overrideInvoker = overrideInvoker ?? throw new ArgumentNullException(nameof(overrideInvoker));
    }

    public bool IsKeepingSystemAwake
    {
        get
        {
            lock (_sync)
            {
                return _isKeepingAwake;
            }
        }
    }

    public void SetKeepingAwake(bool keepAwake)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_isKeepingAwake == keepAwake)
            {
                return;
            }

            _isKeepingAwake = keepAwake;
            ApplyState(keepAwake);
        }
    }

    private void ApplyState(bool keepAwake)
    {
        if (_overrideInvoker is not null)
        {
            _overrideInvoker(keepAwake);
            return;
        }

        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var flags = keepAwake ? (EsContinuous | EsSystemRequired) : EsContinuous;
            _ = SetThreadExecutionState(flags);
        }
        catch (Exception)
        {
            // Ignore platform execution-state errors safely.
        }
    }

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint esFlags);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_sync)
        {
            if (_isKeepingAwake)
            {
                _isKeepingAwake = false;
                ApplyState(false);
            }
        }
    }
}
