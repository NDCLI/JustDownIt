using System.Net.NetworkInformation;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Abstractions;

public interface IDownloadRepository
{
    Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(DownloadItem item, CancellationToken ct = default);
    Task UpdateProgressAsync(string downloadId, long downloadedBytes, DownloadStatus status, CancellationToken ct = default);
    Task DeleteAsync(string downloadId, CancellationToken ct = default);
    Task SaveChunksAsync(string downloadId, IReadOnlyList<DownloadChunk> chunks, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default);
    Task AppendLogAsync(string downloadId, string level, string message, CancellationToken ct = default);
    Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(string downloadId, int limit = 200, CancellationToken ct = default);
    Task PruneOldLogsAsync(int maxLogsPerDownload = 500, CancellationToken ct = default) => Task.CompletedTask;
    Task CheckpointWalAsync(CancellationToken ct = default) => Task.CompletedTask;
}

public interface IQueueRepository
{
    Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default);
    Task DeleteAsync(string queueId, CancellationToken ct = default);
}

public interface ICategoryRuleRepository
{
    Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default);
    Task UpsertAsync(CategoryRule rule, CancellationToken ct = default);
    Task DeleteAsync(string ruleId, CancellationToken ct = default);
}

public interface ISettingsRepository
{
    Task<string?> GetAsync(string key, CancellationToken ct = default);
    Task SetAsync(string key, string value, CancellationToken ct = default);
    Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default);
}

public interface ISegmentCoordinator
{
    int WorkStealCount { get; }
    int ActiveWorkerCount { get; }
    bool SequentialMode { get => false; set { } }
    void InitializeSegments(IReadOnlyList<DownloadChunk> initialChunks);
    bool TryAcquireNextSegment(out SegmentLease? lease);
    bool TryStealWork(out SegmentLease? stolenLease);
    bool TryGetCurrentRange(int chunkIndex, out long currentOffset, out long endOffset);
    bool TryClaimBytes(int chunkIndex, int bytesRead, out int acceptedBytes, out long writeOffset, out bool reachedChunkEnd);
    void MarkFlushed(int chunkIndex, long newCommittedOffset);
    void ResetUnflushed(int chunkIndex);
    void MarkCompleted(int chunkIndex);
    void MarkFailed(int chunkIndex);
    void ReleaseToPending(int chunkIndex) => ResetUnflushed(chunkIndex);
    void RequeueActiveAsPending();
    long GetDownloadedBytes();
    long GetContiguousDownloadedPrefixBytes() => GetDownloadedBytes();
    bool AreAllCompleted();
    IReadOnlyList<DownloadChunk> GetSnapshot();
}

public interface IBandwidthLimiter
{
    long GlobalLimitBytesPerSecond { get; set; }
    void SetDownloadLimit(string downloadId, long bytesPerSecond);
    void RemoveDownloadLimit(string downloadId);
    ValueTask ThrottleAsync(string downloadId, int byteCount, CancellationToken ct);
}

public interface IHashVerifier
{
    Task<string> ComputeAsync(string filePath, HashAlgorithmType algorithm, IProgress<double>? progress = null, CancellationToken ct = default);
    Task<HashVerificationResult> VerifyAsync(string filePath, HashAlgorithmType algorithm, string expectedHash, IProgress<double>? progress = null, CancellationToken ct = default);
}

public interface IDownloadProtocolHandler
{
    DownloadProtocol Protocol { get; }
    bool CanHandle(Uri uri);
    Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct);
    Task DownloadAsync(DownloadTaskContext context, CancellationToken ct);
}

public interface IDownloadEngine : IAsyncDisposable
{
    event EventHandler<EngineSnapshot>? SnapshotUpdated;
    event EventHandler<string>? TaskStateChanged { add { } remove { } }
    bool IsIdleTimerRunning { get; }
    Task InitializeAsync(CancellationToken ct = default);
    Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default);
    Task StartAsync(string downloadId, CancellationToken ct = default);
    Task PauseAsync(string downloadId, CancellationToken ct = default);
    Task PauseAllAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task ResumeAsync(string downloadId, CancellationToken ct = default);
    Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default);
    Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default);
    Task RepairRangesAsync(string downloadId, IReadOnlyList<ByteRange> ranges, CancellationToken ct = default) => Task.CompletedTask;
    Task AddMirrorUrlsAsync(string downloadId, IReadOnlyList<string> mirrorUrls, CancellationToken ct = default) => Task.CompletedTask;
    Task SetSequentialModeAsync(string downloadId, bool sequentialMode, CancellationToken ct = default) => Task.CompletedTask;
    long GetContiguousPreviewBytes(string downloadId) => 0;
    Task<int> RetryDeferredNetworkFailuresAsync(CancellationToken ct = default) => Task.FromResult(0);
    IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots();
    int? GetWorkStealCount(string downloadId);
}

public sealed class DownloadTaskContext
{
    private readonly Func<string> _urlProvider;
    private readonly Func<IReadOnlyDictionary<string, string>?> _headersProvider;
    private readonly Func<string?> _cookiesProvider;
    private readonly Func<AuthConfig?> _authProvider;
    private readonly Func<ProxyConfig?> _proxyProvider;
    private readonly Action<int> _liveBytesCallback;
    private readonly Func<string, string, Task> _logCallback;
    private readonly Func<bool> _isNetworkAvailableProvider;
    private readonly Func<int>? _targetWorkerCountProvider;
    private readonly Func<IReadOnlyList<string>>? _mirrorUrlsProvider;

    public DownloadTaskContext(
        DownloadItem item,
        ISegmentCoordinator coordinator,
        ZeroMergeFileWriter fileWriter,
        IBandwidthLimiter bandwidthLimiter,
        int effectiveMaxConnections,
        int bufferFlushSizeBytes,
        int maxRetries,
        int baseRetryDelayMs,
        Func<string> urlProvider,
        Func<IReadOnlyDictionary<string, string>?> headersProvider,
        Func<string?> cookiesProvider,
        Func<AuthConfig?> authProvider,
        Func<ProxyConfig?> proxyProvider,
        Action<int> liveBytesCallback,
        Func<string, string, Task> logCallback,
        int readTimeoutSeconds = 20,
        bool autoReconnectOnNetworkDrop = true,
        bool lowImpactMode = false,
        Func<bool>? isNetworkAvailableProvider = null,
        bool enableTurboAutoScaling = true,
        bool isAcPower = true,
        DownloadPerformanceMode performanceMode = DownloadPerformanceMode.Turbo,
        int activeDownloadCount = 1,
        Func<int>? targetWorkerCountProvider = null,
        bool enableResumeOverlapVerification = true,
        bool sequentialMode = false,
        Func<IReadOnlyList<string>>? mirrorUrlsProvider = null)
    {
        Item = item;
        Coordinator = coordinator;
        FileWriter = fileWriter;
        BandwidthLimiter = bandwidthLimiter;
        EffectiveMaxConnections = Math.Clamp(effectiveMaxConnections, 1, 48);
        BufferFlushSizeBytes = Math.Clamp(bufferFlushSizeBytes, 65_536, 4_194_304);
        MaxRetries = Math.Max(0, maxRetries);
        BaseRetryDelayMs = Math.Max(50, baseRetryDelayMs);
        ReadTimeoutSeconds = Math.Clamp(readTimeoutSeconds, 1, 120);
        AutoReconnectOnNetworkDrop = autoReconnectOnNetworkDrop;
        LowImpactMode = lowImpactMode;
        EnableTurboAutoScaling = enableTurboAutoScaling;
        IsAcPower = isAcPower;
        PerformanceMode = performanceMode;
        ActiveDownloadCount = Math.Max(1, activeDownloadCount);
        EnableResumeOverlapVerification = enableResumeOverlapVerification;
        SequentialMode = sequentialMode;
        _urlProvider = urlProvider;
        _headersProvider = headersProvider;
        _cookiesProvider = cookiesProvider;
        _authProvider = authProvider;
        _proxyProvider = proxyProvider;
        _liveBytesCallback = liveBytesCallback;
        _logCallback = logCallback;
        _isNetworkAvailableProvider = isNetworkAvailableProvider ?? NetworkInterface.GetIsNetworkAvailable;
        _targetWorkerCountProvider = targetWorkerCountProvider;
        _mirrorUrlsProvider = mirrorUrlsProvider;
    }

    public DownloadItem Item { get; }
    public ISegmentCoordinator Coordinator { get; }
    public ZeroMergeFileWriter FileWriter { get; }
    public IBandwidthLimiter BandwidthLimiter { get; }
    public int EffectiveMaxConnections { get; }
    public int BufferFlushSizeBytes { get; }
    public int MaxRetries { get; }
    public int BaseRetryDelayMs { get; }
    public int ReadTimeoutSeconds { get; }
    public bool AutoReconnectOnNetworkDrop { get; }
    public bool LowImpactMode { get; }
    public bool EnableTurboAutoScaling { get; }
    public bool IsAcPower { get; }
    public DownloadPerformanceMode PerformanceMode { get; }
    public int ActiveDownloadCount { get; }
    public bool EnableResumeOverlapVerification { get; }
    public bool SequentialMode { get; }

    public string GetCurrentUrl() => _urlProvider();
    public IReadOnlyList<string> GetMirrorUrls() => _mirrorUrlsProvider?.Invoke() ?? [];
    public IReadOnlyDictionary<string, string>? GetHeaders() => _headersProvider();
    public string? GetCookies() => _cookiesProvider();
    public AuthConfig? GetAuth() => _authProvider();
    public ProxyConfig? GetProxy() => _proxyProvider();
    public bool IsNetworkAvailable() => _isNetworkAvailableProvider();
    public int? GetDynamicTargetWorkerCount() => _targetWorkerCountProvider?.Invoke();
    public void ReportLiveBytes(int byteCount) => _liveBytesCallback(byteCount);
    public Task LogAsync(string level, string message) => _logCallback(level, message);
}
