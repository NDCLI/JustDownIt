using System.Threading;

namespace JustDownIt.Desktop.Services;

/// <summary>
/// Ensures only one desktop instance of JustDownIt runs per Windows user session
/// and signals the active primary instance to restore its main window when launched again.
/// </summary>
public sealed class SingleInstanceGuard : IDisposable
{
    public const string DefaultInstanceKey = "Local\\JustDownIt_SingleInstance_v1";

    private readonly string _eventName;
    private Mutex? _mutex;
    private EventWaitHandle? _activationEvent;
    private RegisteredWaitHandle? _registeredWait;
    private int _disposed;

    public SingleInstanceGuard(string instanceKey = DefaultInstanceKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceKey);

        var mutexName = instanceKey + "_Mutex";
        _eventName = instanceKey + "_ActivateEvent";

        var createdNew = false;
        _mutex = new Mutex(initiallyOwned: true, name: mutexName, out createdNew);
        IsPrimaryInstance = createdNew;

        if (IsPrimaryInstance)
        {
            _activationEvent = new EventWaitHandle(
                initialState: false,
                mode: EventResetMode.AutoReset,
                name: _eventName);

            _registeredWait = ThreadPool.RegisterWaitForSingleObject(
                _activationEvent,
                OnActivationSignaled,
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }
    }

    public bool IsPrimaryInstance { get; }

    public event EventHandler? ActivationRequested;

    /// <summary>
    /// Signals the already-running primary instance to show and activate its main window.
    /// </summary>
    public bool SignalExistingInstance()
    {
        if (IsPrimaryInstance)
        {
            return false;
        }

        try
        {
            using var existingEvent = EventWaitHandle.OpenExisting(_eventName);
            return existingEvent.Set();
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void OnActivationSignaled(object? state, bool timedOut)
    {
        if (timedOut || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        ActivationRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_registeredWait is not null)
        {
            _registeredWait.Unregister(waitObject: null);
            _registeredWait = null;
        }

        _activationEvent?.Dispose();
        _activationEvent = null;

        if (_mutex is not null)
        {
            if (IsPrimaryInstance)
            {
                try
                {
                    _mutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // Ignore if disposed on a different thread during process shutdown.
                }
            }

            _mutex.Dispose();
            _mutex = null;
        }
    }
}
