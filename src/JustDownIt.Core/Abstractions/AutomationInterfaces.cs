using JustDownIt.Core.Models;

namespace JustDownIt.Core.Abstractions;

public interface ICategorizationService
{
    Task<CategorizationResult> ResolveAsync(
        string filename,
        Uri sourceUri,
        string defaultRootDir,
        CancellationToken ct = default);
}

public interface IBatchUrlExpander
{
    IReadOnlyList<string> ExpandPattern(string pattern, int maxResults = 5000);
    IReadOnlyList<string> ParseFromText(string rawText, int maxResults = 5000);
    Task<IReadOnlyList<string>> ImportFromFileAsync(string filePath, int maxResults = 5000, CancellationToken ct = default);
}

public interface IPostProcessor
{
    Task<PostProcessResult> ExecuteAsync(
        DownloadItem item,
        PostProcessOptions options,
        CancellationToken ct = default);
}

public interface ISystemPowerActionExecutor
{
    Task ExecuteAsync(PostCompletionAction action, CancellationToken ct = default);
}

public interface IQueueManager
{
    event EventHandler<QueueCompletedEventArgs>? QueueCompleted;
    Task<IReadOnlyList<DownloadQueue>> GetQueuesAsync(CancellationToken ct = default);
    Task SaveQueueAsync(DownloadQueue queue, CancellationToken ct = default);
    Task DeleteQueueAsync(string queueId, CancellationToken ct = default);
    bool IsWithinScheduleWindow(DownloadQueue queue, DateTimeOffset now);
    Task DispatchPendingAsync(DateTimeOffset? now = null, CancellationToken ct = default);
}

public interface ISchedulerService : IAsyncDisposable
{
    bool IsRunning { get; }
    void Start();
    Task StopAsync();
}
