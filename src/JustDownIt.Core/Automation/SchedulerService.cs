using System.Diagnostics;
using JustDownIt.Core.Abstractions;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Automation;

/// <summary>
/// Evaluates queue schedule windows, dispatches queued downloads immediately on task completion,
/// retries deferred Marathon network failures, and runs periodic SQLite WAL/log maintenance.
/// </summary>
public sealed class SchedulerService : ISchedulerService
{
    private static readonly TimeSpan MaintenanceInterval = TimeSpan.FromMinutes(30);

    private readonly IQueueManager _queueManager;
    private readonly ILogger<SchedulerService> _logger;
    private readonly IDownloadEngine? _engine;
    private readonly IDownloadRepository? _downloadRepository;
    private readonly TimeSpan _interval;
    private readonly object _sync = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private long _lastMaintenanceTimestamp;
    private int _immediateDispatchPending;

    public SchedulerService(
        IQueueManager queueManager,
        ILogger<SchedulerService> logger,
        TimeSpan? pollInterval = null,
        IDownloadEngine? engine = null,
        IDownloadRepository? downloadRepository = null)
    {
        _queueManager = queueManager ?? throw new ArgumentNullException(nameof(queueManager));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _interval = pollInterval ?? TimeSpan.FromSeconds(30);
        _engine = engine;
        _downloadRepository = downloadRepository;
        _lastMaintenanceTimestamp = Stopwatch.GetTimestamp();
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
            if (_engine is not null)
            {
                _engine.TaskStateChanged += OnEngineTaskStateChanged;
            }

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

        if (_engine is not null)
        {
            _engine.TaskStateChanged -= OnEngineTaskStateChanged;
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

    private void OnEngineTaskStateChanged(object? sender, string downloadId)
    {
        if (Interlocked.Exchange(ref _immediateDispatchPending, 1) != 0)
        {
            return;
        }

        CancellationToken ct;
        lock (_sync)
        {
            if (_cts is null || _cts.IsCancellationRequested)
            {
                Interlocked.Exchange(ref _immediateDispatchPending, 0);
                return;
            }

            ct = _cts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                await _queueManager.DispatchPendingAsync(DateTimeOffset.Now, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected on shutdown.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Immediate queue dispatch after task state change failed.");
            }
            finally
            {
                Interlocked.Exchange(ref _immediateDispatchPending, 0);
            }
        }, CancellationToken.None);
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_interval);
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
        {
            try
            {
                if (_engine is not null)
                {
                    await _engine.RetryDeferredNetworkFailuresAsync(ct).ConfigureAwait(false);
                }

                await _queueManager.DispatchPendingAsync(DateTimeOffset.Now, ct).ConfigureAwait(false);

                if (_downloadRepository is not null &&
                    Stopwatch.GetElapsedTime(_lastMaintenanceTimestamp) >= MaintenanceInterval)
                {
                    _lastMaintenanceTimestamp = Stopwatch.GetTimestamp();
                    await _downloadRepository.PruneOldLogsAsync(500, ct).ConfigureAwait(false);
                    await _downloadRepository.CheckpointWalAsync(ct).ConfigureAwait(false);
                }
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
