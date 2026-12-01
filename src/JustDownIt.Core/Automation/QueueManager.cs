using System.Globalization;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Automation;

/// <summary>
/// Manages independent download queues, enforces per-queue concurrency and schedule windows,
/// and raises <see cref="QueueCompleted"/> when a queue drains with a configured post-action.
/// </summary>
public sealed class QueueManager : IQueueManager, IDisposable
{
    private readonly IQueueRepository _queueRepository;
    private readonly IDownloadRepository _downloadRepository;
    private readonly IDownloadEngine _engine;
    private readonly PortableSettings _settings;
    private readonly SemaphoreSlim _dispatchLock = new(1, 1);
    private readonly HashSet<string> _queuesWithActiveCycle = new(StringComparer.Ordinal);

    public QueueManager(
        IQueueRepository queueRepository,
        IDownloadRepository downloadRepository,
        IDownloadEngine engine,
        PortableSettings? settings = null)
    {
        _queueRepository = queueRepository ?? throw new ArgumentNullException(nameof(queueRepository));
        _downloadRepository = downloadRepository ?? throw new ArgumentNullException(nameof(downloadRepository));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _settings = settings ?? new PortableSettings();
    }

    public event EventHandler<QueueCompletedEventArgs>? QueueCompleted;

    public Task<IReadOnlyList<DownloadQueue>> GetQueuesAsync(CancellationToken ct = default) =>
        _queueRepository.GetAllAsync(ct);

    public Task SaveQueueAsync(DownloadQueue queue, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return _queueRepository.UpsertAsync(queue, ct);
    }

    public Task DeleteQueueAsync(string queueId, CancellationToken ct = default) =>
        _queueRepository.DeleteAsync(queueId, ct);

    public bool IsWithinScheduleWindow(DownloadQueue queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);

        if (!queue.ScheduleEnabled)
        {
            return true;
        }

        var local = now.LocalDateTime;
        var dayBit = 1 << (int)local.DayOfWeek;
        if ((queue.DaysMask & dayBit) == 0)
        {
            return false;
        }

        if (!TimeOnly.TryParseExact(queue.StartTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
            !TimeOnly.TryParseExact(queue.StopTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var stop))
        {
            return true;
        }

        var current = TimeOnly.FromDateTime(local);
        return start <= stop
            ? current >= start && current <= stop
            : current >= start || current <= stop;
    }

    public async Task DispatchPendingAsync(DateTimeOffset? now = null, CancellationToken ct = default)
    {
        await _dispatchLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var effectiveNow = now ?? DateTimeOffset.Now;
            var queues = await _queueRepository.GetAllAsync(ct).ConfigureAwait(false);
            var downloads = await _downloadRepository.GetAllAsync(ct).ConfigureAwait(false);

            foreach (var queue in queues)
            {
                var inQueue = downloads.Where(d => string.Equals(d.QueueId, queue.Id, StringComparison.Ordinal)).ToList();
                var active = inQueue.Where(static d =>
                    d.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Verifying or DownloadStatus.PostProcessing).ToList();
                var queued = inQueue.Where(static d => d.Status == DownloadStatus.Queued)
                    .OrderBy(static d => d.CreatedAt)
                    .ToList();

                if (!IsWithinScheduleWindow(queue, effectiveNow))
                {
                    foreach (var running in active)
                    {
                        await _engine.PauseAsync(running.Id, ct).ConfigureAwait(false);
                    }

                    continue;
                }

                if (active.Count > 0 || queued.Count > 0)
                {
                    _queuesWithActiveCycle.Add(queue.Id);
                }

                var isHeavyOrEco = _settings.PerformanceMode is DownloadPerformanceMode.Heavy24x7 or DownloadPerformanceMode.Eco ||
                                   (_settings.PerformanceMode == DownloadPerformanceMode.Auto && queued.Count >= 10);
                var effectiveLimit = isHeavyOrEco
                    ? Math.Clamp(Math.Min(queue.MaxConcurrent, 2), 1, 2)
                    : Math.Clamp(queue.MaxConcurrent, 1, 16);
                var slotsAvailable = Math.Max(0, effectiveLimit - active.Count);
                for (var i = 0; i < Math.Min(slotsAvailable, queued.Count); i++)
                {
                    await _engine.StartAsync(queued[i].Id, ct).ConfigureAwait(false);
                }

                if (active.Count == 0 && queued.Count == 0 && _queuesWithActiveCycle.Remove(queue.Id))
                {
                    if (queue.PostAction != PostCompletionAction.None)
                    {
                        QueueCompleted?.Invoke(this, new QueueCompletedEventArgs(queue.Id, queue.Name, queue.PostAction));
                    }
                }
            }
        }
        finally
        {
            _dispatchLock.Release();
        }
    }

    public void Dispose() => _dispatchLock.Dispose();
}
