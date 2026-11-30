using JustDownIt.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Automation;

/// <summary>
/// Periodically evaluates queue schedule windows and dispatches queued downloads.
/// </summary>
public sealed class SchedulerService : ISchedulerService
{
    private readonly IQueueManager _queueManager;
    private readonly ILogger<SchedulerService> _logger;
    private readonly TimeSpan _interval;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    public SchedulerService(
        IQueueManager queueManager,
        ILogger<SchedulerService> logger,
        TimeSpan? pollInterval = null)
    {
        _queueManager = queueManager ?? throw new ArgumentNullException(nameof(queueManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _interval = pollInterval ?? TimeSpan.FromSeconds(30);
    }

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _loopTask is not null && !_loopTask.IsCompleted;
            }
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_loopTask is not null && !_loopTask.IsCompleted)
            {
                return;
            }

            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loopTask = Task.Run(() => RunLoopAsync(ct), CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_sync)
        {
            cts = _cts;
            task = _loopTask;
            _cts = null;
            _loopTask = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (task is not null)
            {
                try
                {
                    await task.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on shutdown.
                }
            }

            cts.Dispose();
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_interval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await _queueManager.DispatchPendingAsync(DateTimeOffset.Now, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scheduler dispatch tick encountered an error.");
            }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
