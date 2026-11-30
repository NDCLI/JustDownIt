using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone4;

public sealed class QueueManagerAndSchedulerTests
{
    private sealed class FakeQueueRepo : IQueueRepository
    {
        public List<DownloadQueue> Queues { get; } = [];
        public Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadQueue>>(Queues);
        public Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string queueId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeDownloadRepo : IDownloadRepository
    {
        public List<DownloadItem> Items { get; } = [];
        public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default) => Task.FromResult(Items.Find(i => i.Id == id));
        public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadItem>>(Items);
        public Task UpsertAsync(DownloadItem item, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateProgressAsync(string downloadId, long downloadedBytes, DownloadStatus status, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveChunksAsync(string downloadId, IReadOnlyList<DownloadChunk> chunks, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadChunk>>([]);
        public Task AppendLogAsync(string downloadId, string level, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(string downloadId, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadLogEntry>>([]);
    }

    private sealed class FakeEngine : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public List<string> Started { get; } = [];
        public List<string> Paused { get; } = [];
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default) => throw new NotSupportedException();
        public Task StartAsync(string downloadId, CancellationToken ct = default) { Started.Add(downloadId); return Task.CompletedTask; }
        public Task PauseAsync(string downloadId, CancellationToken ct = default) { Paused.Add(downloadId); return Task.CompletedTask; }
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void IsWithinScheduleWindow_HandlesDaytimeAndMidnightWrappingWindows()
    {
        var manager = new QueueManager(new FakeQueueRepo(), new FakeDownloadRepo(), new FakeEngine());

        var nightQueue = new DownloadQueue
        {
            Id = "night",
            Name = "Night",
            ScheduleEnabled = true,
            StartTime = "22:00",
            StopTime = "06:00",
            DaysMask = 127
        };

        var at23 = new DateTimeOffset(2026, 11, 30, 23, 30, 0, TimeSpan.Zero).ToLocalTime();
        var at03 = new DateTimeOffset(2026, 11, 30, 3, 15, 0, TimeSpan.Zero).ToLocalTime();
        var at14 = new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.Zero).ToLocalTime();

        Assert.True(manager.IsWithinScheduleWindow(nightQueue, new DateTimeOffset(2026, 11, 30, 23, 30, 0, TimeZoneInfo.Local.GetUtcOffset(DateTime.Now))));
        Assert.True(manager.IsWithinScheduleWindow(nightQueue, new DateTimeOffset(2026, 11, 30, 3, 15, 0, TimeZoneInfo.Local.GetUtcOffset(DateTime.Now))));
        Assert.False(manager.IsWithinScheduleWindow(nightQueue, new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeZoneInfo.Local.GetUtcOffset(DateTime.Now))));
        _ = at23; _ = at03; _ = at14;
    }

    [Fact]
    public async Task DispatchPendingAsync_RespectsMaxConcurrentPausesOutsideWindowAndFiresCompletion()
    {
        var qRepo = new FakeQueueRepo();
        var dRepo = new FakeDownloadRepo();
        var engine = new FakeEngine();

        var q = new DownloadQueue
        {
            Id = "night",
            Name = "Night Queue",
            MaxConcurrent = 2,
            ScheduleEnabled = true,
            StartTime = "00:00",
            StopTime = "06:00",
            DaysMask = 127,
            PostAction = PostCompletionAction.Hibernate
        };
        qRepo.Queues.Add(q);

        var t0 = DateTimeOffset.UtcNow;
        dRepo.Items.AddRange(
        [
            new DownloadItem { Id = "d1", QueueId = "night", Status = DownloadStatus.Queued, CreatedAt = t0 },
            new DownloadItem { Id = "d2", QueueId = "night", Status = DownloadStatus.Queued, CreatedAt = t0.AddSeconds(1) },
            new DownloadItem { Id = "d3", QueueId = "night", Status = DownloadStatus.Queued, CreatedAt = t0.AddSeconds(2) }
        ]);

        var manager = new QueueManager(qRepo, dRepo, engine);
        QueueCompletedEventArgs? completedEvent = null;
        manager.QueueCompleted += (_, args) => completedEvent = args;

        var offset = TimeZoneInfo.Local.GetUtcOffset(DateTime.Now);
        var insideWindow = new DateTimeOffset(2026, 11, 30, 2, 0, 0, offset);
        var outsideWindow = new DateTimeOffset(2026, 11, 30, 12, 0, 0, offset);

        // Inside window: starts only MaxConcurrent (2) oldest queued items.
        await manager.DispatchPendingAsync(insideWindow);
        Assert.Equal(["d1", "d2"], engine.Started);

        // Simulate d1/d2 running when window closes -> paused.
        dRepo.Items[0].Status = DownloadStatus.Downloading;
        dRepo.Items[1].Status = DownloadStatus.Downloading;
        await manager.DispatchPendingAsync(outsideWindow);
        Assert.Equal(["d1", "d2"], engine.Paused);

        // Simulate all finished inside window -> fires QueueCompleted once.
        foreach (var item in dRepo.Items)
        {
            item.Status = DownloadStatus.Completed;
        }

        await manager.DispatchPendingAsync(insideWindow);
        Assert.NotNull(completedEvent);
        Assert.Equal(PostCompletionAction.Hibernate, completedEvent.Action);

        // Scheduler starts & stops cleanly.
        await using var scheduler = new SchedulerService(manager, NullLogger<SchedulerService>.Instance, TimeSpan.FromMilliseconds(50));
        scheduler.Start();
        Assert.True(scheduler.IsRunning);
        await scheduler.StopAsync();
        Assert.False(scheduler.IsRunning);
    }
}
