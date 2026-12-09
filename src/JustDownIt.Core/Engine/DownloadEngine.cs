using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Engine;

/// <summary>
/// Orchestrates multi-protocol downloads, SQLite chunk checkpointing, hash verification,
/// link refresh, and Zero-CPU idle timer management.
/// </summary>
public sealed class DownloadEngine : IDownloadEngine
{
    private readonly IDownloadRepository _repository;
    private readonly IReadOnlyList<IDownloadProtocolHandler> _protocolHandlers;
    private readonly IBandwidthLimiter _bandwidthLimiter;
    private readonly IHashVerifier _hashVerifier;
    private readonly PortableSettings _settings;
    private readonly IEcoPowerService? _ecoPowerService;
    private readonly IPostProcessor? _postProcessor;
    private readonly DiskBackpressureController _diskBackpressure;
    private readonly ISiteRulesService? _siteRulesService;
    private readonly IHostResolverService? _hostResolver;
    private readonly IDebridService? _debridService;
    private readonly ITlsImpersonationService? _tlsImpersonationService;
    private readonly ILogger<DownloadEngine> _logger;

    private readonly ConcurrentDictionary<string, ActiveSession> _activeSessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _sessionLifecycleTasks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _deletedDownloadIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _completedWorkStealCounts = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _networkInterruptedDownloadIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (DateTimeOffset NextRetryUtc, int Attempt)> _deferredNetworkRetries = new(StringComparer.Ordinal);
    private readonly object _timerLock = new();
    private CancellationTokenSource? _idleLoopCts;
    private Task? _idleLoopTask;
    private int _disposed;

    public DownloadEngine(
        IDownloadRepository repository,
        IEnumerable<IDownloadProtocolHandler> protocolHandlers,
        IBandwidthLimiter bandwidthLimiter,
        IHashVerifier hashVerifier,
        PortableSettings? settings,
        ILogger<DownloadEngine> logger,
        IEcoPowerService? ecoPowerService = null,
        IPostProcessor? postProcessor = null,
        DiskBackpressureController? diskBackpressure = null,
        ISiteRulesService? siteRulesService = null,
        IHostResolverService? hostResolver = null,
        IDebridService? debridService = null,
        ITlsImpersonationService? tlsImpersonationService = null)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _protocolHandlers = (protocolHandlers ?? throw new ArgumentNullException(nameof(protocolHandlers))).ToList();
        _bandwidthLimiter = bandwidthLimiter ?? throw new ArgumentNullException(nameof(bandwidthLimiter));
        _hashVerifier = hashVerifier ?? throw new ArgumentNullException(nameof(hashVerifier));
        _settings = settings ?? new PortableSettings();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _ecoPowerService = ecoPowerService;
        _postProcessor = postProcessor;
        _diskBackpressure = diskBackpressure ?? new DiskBackpressureController(
            Math.Clamp(_settings.MaxWriteBufferRamMb, 16, 1024) * 1_048_576L);
        _siteRulesService = siteRulesService;
        _hostResolver = hostResolver;
        _debridService = debridService;
        _tlsImpersonationService = tlsImpersonationService;

        _bandwidthLimiter.GlobalLimitBytesPerSecond = _settings.GlobalSpeedLimitBps;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
    }

    public event EventHandler<EngineSnapshot>? SnapshotUpdated;
    public event EventHandler<string>? TaskStateChanged;

    public bool IsIdleTimerRunning
    {
        get
        {
            lock (_timerLock)
            {
                return _idleLoopTask is not null && !_idleLoopTask.IsCompleted;
            }
        }
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        _ecoPowerService?.SetActiveDownloadCount(0);
        var items = await _repository.GetAllAsync(ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Verifying or DownloadStatus.PostProcessing)
            {
                item.Status = DownloadStatus.Paused;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                await _repository.UpsertAsync(item, ct).ConfigureAwait(false);

                var chunks = await _repository.GetChunksAsync(item.Id, ct).ConfigureAwait(false);
                if (chunks.Count > 0)
                {
                    foreach (var chunk in chunks)
                    {
                        if (chunk.State == ChunkState.Active)
                        {
                            chunk.State = ChunkState.Pending;
                            chunk.UpdatedAt = DateTimeOffset.UtcNow;
                        }
                    }

                    await _repository.SaveChunksAsync(item.Id, chunks, ct).ConfigureAwait(false);
                }
            }
        }
    }

    public async Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (_siteRulesService is not null)
        {
            request = _siteRulesService.ApplyRule(request);
        }

        var uri = new Uri(request.Url, UriKind.Absolute);
        var handler = ResolveHandler(uri);
        var saveDir = Path.GetFullPath(request.SaveDirectory);
        Directory.CreateDirectory(saveDir);

        var now = DateTimeOffset.UtcNow;
        var rawInitialName = !string.IsNullOrWhiteSpace(request.Filename)
            ? request.Filename
            : Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        var initialFilename = SanitizeLeafFilename(rawInitialName);

        var id = Guid.NewGuid().ToString("N");
        var finalPath = EnsurePathInsideDirectory(saveDir, GetUniqueFinalPath(Path.Combine(saveDir, initialFilename)));
        var actualFilename = Path.GetFileName(finalPath);

        var item = new DownloadItem
        {
            Id = id,
            Url = request.Url,
            OriginalUrl = request.Url,
            Filename = actualFilename,
            SaveDirectory = saveDir,
            FinalPath = finalPath,
            TempPath = finalPath + ".jdi.part",
            Protocol = handler.Protocol,
            Status = DownloadStatus.Queued,
            Category = string.IsNullOrWhiteSpace(request.Category) ? "General" : request.Category,
            QueueId = string.IsNullOrWhiteSpace(request.QueueId) ? "main" : request.QueueId,
            TotalBytes = -1,
            DownloadedBytes = 0,
            SupportsRanges = false,
            HeadersJson = request.Headers is not null ? JsonSerializer.Serialize(request.Headers) : null,
            CookiesJson = request.Cookies,
            AuthType = request.Auth?.Type ?? AuthType.None,
            AuthPayload = request.Auth is not null ? JsonSerializer.Serialize(request.Auth) : null,
            ProxyJson = request.Proxy is not null ? JsonSerializer.Serialize(request.Proxy) : null,
            MaxConnections = Math.Clamp(request.MaxConnections > 0 ? request.MaxConnections : _settings.DefaultMaxConnections, 1, 48),
            SpeedLimitBps = Math.Max(0, request.SpeedLimitBps),
            ExpectedHashAlgo = request.ExpectedHashAlgo?.ToString(),
            ExpectedHashValue = request.ExpectedHashValue,
            MirrorUrlsJson = request.MirrorUrls is { Count: > 0 }
                ? JsonSerializer.Serialize(request.MirrorUrls.Where(static u => !string.IsNullOrWhiteSpace(u)).Distinct(StringComparer.OrdinalIgnoreCase).ToList())
                : null,
            SequentialMode = request.SequentialMode,
            CreatedAt = now,
            UpdatedAt = now
        };

        await _repository.UpsertAsync(item, ct).ConfigureAwait(false);
        await _repository.AppendLogAsync(item.Id, "Info", $"Enqueued {item.Url}", ct).ConfigureAwait(false);

        if (request.AutoStart)
        {
            await StartAsync(item.Id, ct).ConfigureAwait(false);
        }

        return item;
    }

    public async Task StartAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (_activeSessions.ContainsKey(downloadId))
        {
            return;
        }

        var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' not found.");

        if (item.Status == DownloadStatus.Completed)
        {
            return;
        }

        var uri = new Uri(item.Url, UriKind.Absolute);
        var handler = ResolveHandler(uri);

        _deletedDownloadIds.TryRemove(downloadId, out _);

        var session = new ActiveSession(item);
        if (!_activeSessions.TryAdd(downloadId, session))
        {
            session.Dispose();
            return;
        }

        _ecoPowerService?.SetActiveDownloadCount(_activeSessions.Count);

        if (item.Status is DownloadStatus.Paused or DownloadStatus.Failed)
        {
            _networkInterruptedDownloadIds.TryRemove(downloadId, out _);
            _deferredNetworkRetries.TryRemove(downloadId, out _);
            item.Status = DownloadStatus.Queued;
            item.ErrorMessage = null;
            item.UpdatedAt = DateTimeOffset.UtcNow;
            await _repository.UpsertAsync(item, ct).ConfigureAwait(false);
        }

        EnsureMonitorLoopRunning();

        var runTask = Task.Run(() => ExecuteSessionAsync(session, handler), CancellationToken.None);
        session.RunTask = runTask;
        _sessionLifecycleTasks[downloadId] = runTask;
        await Task.Yield();
    }

    public async Task PauseAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        if (_activeSessions.TryGetValue(downloadId, out var session))
        {
            session.RequestedStopStatus = DownloadStatus.Paused;
            await session.CancelAsync().ConfigureAwait(false);
            await WaitForSessionLifecycleAsync(downloadId, session.RunTask, ct).ConfigureAwait(false);
        }
        else if (_sessionLifecycleTasks.TryGetValue(downloadId, out var tearingDown))
        {
            await WaitForSessionLifecycleAsync(downloadId, tearingDown, ct).ConfigureAwait(false);
        }
        else
        {
            var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
            if (item is not null && item.Status is DownloadStatus.Queued or DownloadStatus.Failed)
            {
                item.Status = DownloadStatus.Paused;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                await _repository.UpsertAsync(item, ct).ConfigureAwait(false);
            }
        }
    }

    public async Task PauseAllAsync(CancellationToken ct = default)
    {
        var sessions = _activeSessions.Values.ToArray();
        if (sessions.Length == 0)
        {
            return;
        }

        foreach (var session in sessions)
        {
            session.RequestedStopStatus = DownloadStatus.Paused;
        }

        await Task.WhenAll(sessions.Select(static s => s.CancelAsync())).ConfigureAwait(false);
        await Task.WhenAll(sessions.Select(s => WaitForSessionLifecycleAsync(s.Item.Id, s.RunTask, ct))).ConfigureAwait(false);
    }

    public Task ResumeAsync(string downloadId, CancellationToken ct = default) =>
        StartAsync(downloadId, ct);

    public async Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        _networkInterruptedDownloadIds.TryRemove(downloadId, out _);
        _deferredNetworkRetries.TryRemove(downloadId, out _);
        _deletedDownloadIds.TryAdd(downloadId, 0);

        Task? lifecycleTask = null;
        if (_activeSessions.TryGetValue(downloadId, out var session))
        {
            session.RequestedStopStatus = DownloadStatus.Canceled;
            await session.CancelAsync().ConfigureAwait(false);
            lifecycleTask = session.RunTask;
        }

        if (lifecycleTask is null && _sessionLifecycleTasks.TryGetValue(downloadId, out var pendingLifecycle))
        {
            lifecycleTask = pendingLifecycle;
        }

        await WaitForSessionLifecycleAsync(downloadId, lifecycleTask, ct).ConfigureAwait(false);

        var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
        if (item is not null)
        {
            if (!deleteFiles)
            {
                item.Status = DownloadStatus.Canceled;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                try
                {
                    await _repository.UpsertAsync(item, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(ex, "Skipping canceled status upsert for {DownloadId} during concurrent removal.", downloadId);
                    }
                }
            }
            else
            {
                await TryDeleteFileWithRetryAsync(item.TempPath).ConfigureAwait(false);
                await TryDeleteFileWithRetryAsync(item.FinalPath).ConfigureAwait(false);
            }
        }
    }

    private async Task WaitForSessionLifecycleAsync(string downloadId, Task? runTask, CancellationToken ct)
    {
        if (runTask is null || runTask.IsCompleted)
        {
            return;
        }

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));
            await runTask.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Timed out waiting for session {DownloadId} teardown after 10s; continuing safely.", downloadId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "Session {DownloadId} ended with exception during teardown.", downloadId);
            }
        }
    }

    public async Task RefreshDownloadUrlAsync(
        string downloadId,
        string newUrl,
        IReadOnlyDictionary<string, string>? newHeaders = null,
        string? cookies = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newUrl);

        _ = new Uri(newUrl, UriKind.Absolute);

        var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' not found.");

        item.Url = newUrl;
        if (newHeaders is not null)
        {
            item.HeadersJson = JsonSerializer.Serialize(newHeaders);
        }

        if (cookies is not null)
        {
            item.CookiesJson = cookies;
        }

        item.ErrorMessage = null;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(item, ct).ConfigureAwait(false);
        await _repository.AppendLogAsync(downloadId, "Info", $"Refreshed download URL to {newUrl}", ct).ConfigureAwait(false);

        if (_activeSessions.TryGetValue(downloadId, out var session))
        {
            session.UpdateLiveSource(newUrl, newHeaders, cookies);
        }
        else if (item.Status is DownloadStatus.Failed or DownloadStatus.Paused)
        {
            await ResumeAsync(downloadId, ct).ConfigureAwait(false);
        }
    }

    public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots()
    {
        return _activeSessions.Values
            .Select(static s => s.BuildSnapshot())
            .ToList();
    }

    public int? GetWorkStealCount(string downloadId)
    {
        if (_activeSessions.TryGetValue(downloadId, out var session))
        {
            return session.Coordinator.WorkStealCount;
        }

        return _completedWorkStealCounts.TryGetValue(downloadId, out var count) ? count : null;
    }

    public DiskBackpressureController DiskBackpressure => _diskBackpressure;

    public async Task RepairRangesAsync(string downloadId, IReadOnlyList<ByteRange> ranges, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(ranges);

        await PauseAsync(downloadId, ct).ConfigureAwait(false);

        var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' not found.");

        if (!item.SupportsRanges || item.TotalBytes <= 0)
        {
            throw new InvalidOperationException("Targeted range repair requires a completed or range-capable download with known size.");
        }

        var repairChunks = SegmentCoordinator.CreateRepairChunks(item.Id, ranges, item.TotalBytes);
        if (repairChunks.Count == 0)
        {
            return;
        }

        if (!File.Exists(item.TempPath) && File.Exists(item.FinalPath))
        {
            File.Move(item.FinalPath, item.TempPath, overwrite: true);
        }

        if (!File.Exists(item.TempPath))
        {
            throw new FileNotFoundException("Cannot repair missing download file.", item.TempPath);
        }

        var totalRepairBytes = repairChunks.Sum(static c => (c.EndOffset - c.StartOffset) + 1);
        await _repository.SaveChunksAsync(item.Id, repairChunks, ct).ConfigureAwait(false);

        item.Status = DownloadStatus.Paused;
        item.ErrorMessage = null;
        item.HashVerified = null;
        item.ActualHashValue = null;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(item, ct).ConfigureAwait(false);
        await _repository.AppendLogAsync(
            item.Id,
            "Info",
            $"Targeted repair scheduled for {repairChunks.Count} range(s) ({totalRepairBytes:N0} bytes).",
            ct).ConfigureAwait(false);

        await StartAsync(item.Id, ct).ConfigureAwait(false);
    }

    public async Task AddMirrorUrlsAsync(string downloadId, IReadOnlyList<string> mirrorUrls, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(mirrorUrls);

        var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' not found.");

        var existing = DeserializeMirrorUrls(item.MirrorUrlsJson).ToList();
        var merged = existing
            .Concat(mirrorUrls)
            .Where(static u => !string.IsNullOrWhiteSpace(u) && Uri.TryCreate(u.Trim(), UriKind.Absolute, out _))
            .Select(static u => u.Trim())
            .Where(u => !string.Equals(u, item.Url, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        item.MirrorUrlsJson = merged.Count > 0 ? JsonSerializer.Serialize(merged) : null;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(item, ct).ConfigureAwait(false);

        if (_activeSessions.TryGetValue(downloadId, out var session))
        {
            session.UpdateMirrorUrls(merged);
        }

        await _repository.AppendLogAsync(downloadId, "Info", $"Updated mirrors ({merged.Count} total).", ct).ConfigureAwait(false);
    }

    public async Task SetSequentialModeAsync(string downloadId, bool sequentialMode, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Download '{downloadId}' not found.");

        item.SequentialMode = sequentialMode;
        item.UpdatedAt = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(item, ct).ConfigureAwait(false);

        if (_activeSessions.TryGetValue(downloadId, out var session))
        {
            session.Coordinator.SequentialMode = sequentialMode;
        }
    }

    public long GetContiguousPreviewBytes(string downloadId)
    {
        if (string.IsNullOrWhiteSpace(downloadId))
        {
            return 0;
        }

        if (_activeSessions.TryGetValue(downloadId, out var session))
        {
            return session.Coordinator.GetContiguousDownloadedPrefixBytes();
        }

        return 0;
    }

    private async Task ExecuteSessionAsync(ActiveSession session, IDownloadProtocolHandler handler)
    {
        var item = session.Item;
        var ct = session.Token;

        try
        {
            _bandwidthLimiter.SetDownloadLimit(item.Id, item.SpeedLimitBps);

            var existingChunks = await _repository.GetChunksAsync(item.Id, ct).ConfigureAwait(false);
            var isFreshProbe = existingChunks.Count == 0 || item.TotalBytes < 0 || !File.Exists(item.TempPath);
            if (isFreshProbe)
            {
                item.DownloadedBytes = 0;
            }
            var effectivePolicy = _ecoPowerService?.GetEffectivePolicy(item.MaxConnections);
            var effectiveMaxConnections = effectivePolicy?.MaxConnectionsPerFile ?? item.MaxConnections;
            var bufferFlushBytes = effectivePolicy?.FlushBufferSizeBytes ?? _settings.BufferFlushSizeAcBytes;

            for (var remoteChangeAttempt = 0; remoteChangeAttempt < 2; remoteChangeAttempt++)
            {
                if (isFreshProbe)
                {
                    item.Status = DownloadStatus.Probing;
                    item.StartedAt ??= DateTimeOffset.UtcNow;
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    await _repository.UpsertAsync(item, ct).ConfigureAwait(false);

                    // Resolve intermediate file-host landing pages (GDrive, MediaFire, Gofile, Archive.org) when enabled.
                    if (_settings.EnableHostResolvers &&
                        _hostResolver is not null &&
                        Uri.TryCreate(session.GetUrl(), UriKind.Absolute, out var currentUri) &&
                        _hostResolver.CanResolve(currentUri))
                    {
                        var resolvedHost = await _hostResolver.ResolveAsync(
                            currentUri,
                            session.GetHeaders(),
                            session.GetCookies(),
                            DeserializeProxy(item.ProxyJson),
                            ct).ConfigureAwait(false);

                        if (resolvedHost is not null && !string.IsNullOrWhiteSpace(resolvedHost.ResolvedUrl))
                        {
                            Dictionary<string, string>? mergedHeaders = null;
                            if (resolvedHost.AdditionalHeaders is { Count: > 0 })
                            {
                                mergedHeaders = session.GetHeaders() is { } existingHeaders
                                    ? new Dictionary<string, string>(existingHeaders, StringComparer.OrdinalIgnoreCase)
                                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                                foreach (var (hk, hv) in resolvedHost.AdditionalHeaders)
                                {
                                    mergedHeaders[hk] = hv;
                                }

                                item.HeadersJson = JsonSerializer.Serialize(mergedHeaders);
                            }

                            if (!string.IsNullOrWhiteSpace(resolvedHost.Cookies))
                            {
                                item.CookiesJson = resolvedHost.Cookies;
                            }

                            item.Url = resolvedHost.ResolvedUrl;
                            session.UpdateLiveSource(resolvedHost.ResolvedUrl, mergedHeaders, resolvedHost.Cookies);

                            if (!string.IsNullOrWhiteSpace(resolvedHost.SuggestedFilename))
                            {
                                var safeResolvedName = SanitizeLeafFilename(resolvedHost.SuggestedFilename);
                                var resolvedPath = EnsurePathInsideDirectory(
                                    item.SaveDirectory,
                                    GetUniqueFinalPath(Path.Combine(item.SaveDirectory, safeResolvedName)));
                                item.Filename = Path.GetFileName(resolvedPath);
                                item.FinalPath = resolvedPath;
                                item.TempPath = resolvedPath + ".jdi.part";
                            }

                            await _repository.AppendLogAsync(
                                item.Id,
                                "Info",
                                $"Host resolver ({resolvedHost.ResolverName ?? "Auto"}) resolved direct URL.",
                                ct).ConfigureAwait(false);
                        }
                    }

                    // Opt-in Debrid link unrestricting (Real-Debrid / AllDebrid / Premiumize / TorBox)
                    if (_debridService is { IsConfigured: true } &&
                        item.Protocol == DownloadProtocol.Http)
                    {
                        var debrid = await _debridService.UnrestrictLinkAsync(session.GetUrl(), ct).ConfigureAwait(false);
                        if (debrid is not null && !string.IsNullOrWhiteSpace(debrid.DirectUrl))
                        {
                            item.Url = debrid.DirectUrl;
                            session.UpdateLiveSource(debrid.DirectUrl, null, null);
                            if (!string.IsNullOrWhiteSpace(debrid.Filename))
                            {
                                var safeDebridName = SanitizeLeafFilename(debrid.Filename);
                                var debridPath = EnsurePathInsideDirectory(
                                    item.SaveDirectory,
                                    GetUniqueFinalPath(Path.Combine(item.SaveDirectory, safeDebridName)));
                                item.Filename = Path.GetFileName(debridPath);
                                item.FinalPath = debridPath;
                                item.TempPath = debridPath + ".jdi.part";
                            }

                            await _repository.AppendLogAsync(
                                item.Id,
                                "Info",
                                $"Debrid ({debrid.ProviderName}) unrestricted direct link.",
                                ct).ConfigureAwait(false);
                        }
                    }

                    var usedTlsImpersonation = false;
                    ProbeResult? probe = null;
                    try
                    {
                        var probeRequest = BuildProbeRequest(item, session);
                        probe = await handler.ProbeAsync(probeRequest, ct).ConfigureAwait(false);
                    }
                    catch (Exception probeEx) when (!ct.IsCancellationRequested && ShouldTryTlsImpersonation(session.GetUrl(), probeEx))
                    {
                        await _repository.AppendLogAsync(
                            item.Id,
                            "Warning",
                            $"Probe blocked ({probeEx.Message}); retrying via curl-impersonate TLS profile ({_settings.TlsImpersonationProfile}).",
                            ct).ConfigureAwait(false);

                        var tlsResult = await _tlsImpersonationService!.DownloadAsync(
                            session.GetUrl(),
                            item.TempPath,
                            session.GetHeaders(),
                            session.GetCookies(),
                            DeserializeProxy(item.ProxyJson),
                            _settings.TlsImpersonationProfile,
                            ct).ConfigureAwait(false);

                        if (!tlsResult.Succeeded)
                        {
                            throw new IOException($"TLS impersonation fallback failed: {tlsResult.DiagnosticMessage}", probeEx);
                        }

                        item.TotalBytes = tlsResult.BytesDownloaded;
                        item.DownloadedBytes = tlsResult.BytesDownloaded;
                        item.SupportsRanges = false;
                        existingChunks =
                        [
                            new DownloadChunk
                            {
                                DownloadId = item.Id,
                                ChunkIndex = 0,
                                StartOffset = 0,
                                EndOffset = Math.Max(0, tlsResult.BytesDownloaded - 1),
                                CurrentOffset = tlsResult.BytesDownloaded,
                                State = ChunkState.Completed,
                                UpdatedAt = DateTimeOffset.UtcNow
                            }
                        ];
                        session.Coordinator.InitializeSegments(existingChunks);
                        await _repository.SaveChunksAsync(item.Id, existingChunks, ct).ConfigureAwait(false);
                        await _repository.AppendLogAsync(item.Id, "Info", tlsResult.DiagnosticMessage, ct).ConfigureAwait(false);
                        usedTlsImpersonation = true;
                    }

                    if (usedTlsImpersonation)
                    {
                        break;
                    }

                    item.Url = probe!.FinalUrl;
                    session.UpdateLiveSource(probe.FinalUrl, null, null);
                    item.TotalBytes = probe.TotalBytes;
                    item.SupportsRanges = probe.SupportsRanges;
                    item.ETag = probe.ETag;
                    item.LastModified = probe.LastModified;
                    item.MimeType = probe.MimeType;

                    if (!string.IsNullOrWhiteSpace(probe.SuggestedFilename) &&
                        string.Equals(item.Filename, Path.GetFileName(item.FinalPath), StringComparison.Ordinal))
                    {
                        var safeSuggested = SanitizeLeafFilename(probe.SuggestedFilename);
                        var resolved = EnsurePathInsideDirectory(
                            item.SaveDirectory,
                            GetUniqueFinalPath(Path.Combine(item.SaveDirectory, safeSuggested)));
                        item.Filename = Path.GetFileName(resolved);
                        item.FinalPath = resolved;
                        item.TempPath = resolved + ".jdi.part";
                    }

                    existingChunks = SegmentCoordinator.CreateInitialChunks(
                        item.Id,
                        item.TotalBytes,
                        effectiveMaxConnections,
                        item.SupportsRanges,
                        sequentialMode: item.SequentialMode);

                    await _repository.SaveChunksAsync(item.Id, existingChunks, ct).ConfigureAwait(false);
                    await _repository.AppendLogAsync(
                        item.Id,
                        "Info",
                        $"Probe complete: {item.TotalBytes} bytes, Ranges={item.SupportsRanges}, Chunks={existingChunks.Count}, Proto={probe.NegotiatedHttpVersion ?? item.Protocol.ToString()}",
                        ct).ConfigureAwait(false);
                }

                session.Coordinator.SequentialMode = item.SequentialMode;
                session.Coordinator.InitializeSegments(existingChunks);
                if (item.TotalBytes > 0)
                {
                    var remainingNeeded = Math.Max(0L, item.TotalBytes - session.Coordinator.GetDownloadedBytes());
                    var reserveBytes = Math.Max(0L, _settings.MinimumFreeDiskSpaceMb) * 1_048_576L;
                    if (!HasSufficientDiskSpace(item.SaveDirectory, remainingNeeded, reserveBytes, out var freeBytes))
                    {
                        throw new IOException(
                            $"Insufficient disk space in '{item.SaveDirectory}': need {remainingNeeded + reserveBytes:N0} bytes (including reserve), only {freeBytes:N0} bytes free.");
                    }
                }

                item.Status = DownloadStatus.Downloading;
                item.ErrorMessage = null;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                await _repository.UpsertAsync(item, ct).ConfigureAwait(false);

                try
                {
                    _diskBackpressure.MaxInFlightBytes = Math.Clamp(_settings.MaxWriteBufferRamMb, 16, 1024) * 1_048_576L;
                    var effectiveMode = _ecoPowerService?.ResolveEffectiveMode(item.TotalBytes) ?? _settings.PerformanceMode;
                    await using var writer = new ZeroMergeFileWriter(item.TempPath, item.TotalBytes, _diskBackpressure);
                    var context = new DownloadTaskContext(
                        item: item,
                        coordinator: session.Coordinator,
                        fileWriter: writer,
                        bandwidthLimiter: _bandwidthLimiter,
                        effectiveMaxConnections: effectiveMaxConnections,
                        bufferFlushSizeBytes: bufferFlushBytes,
                        maxRetries: effectiveMode == DownloadPerformanceMode.Heavy24x7
                            ? Math.Max(_settings.MaxRetries, 8)
                            : _settings.MaxRetries,
                        baseRetryDelayMs: _settings.BaseRetryDelayMs,
                        urlProvider: session.GetUrl,
                        headersProvider: session.GetHeaders,
                        cookiesProvider: session.GetCookies,
                        authProvider: () => DeserializeAuth(item.AuthPayload),
                        proxyProvider: () => DeserializeProxy(item.ProxyJson),
                        liveBytesCallback: session.AddSpeedSampleBytes,
                        logCallback: (lvl, msg) => _repository.AppendLogAsync(item.Id, lvl, msg, CancellationToken.None),
                        readTimeoutSeconds: _settings.ReadTimeoutSeconds,
                        autoReconnectOnNetworkDrop: _settings.AutoReconnectOnNetworkDrop,
                        lowImpactMode: _settings.LowImpactPerformanceMode || effectiveMode == DownloadPerformanceMode.Eco,
                        enableTurboAutoScaling: _settings.EnableTurboAutoScaling && effectiveMode == DownloadPerformanceMode.Turbo,
                        isAcPower: (_ecoPowerService?.CurrentProfile ?? PowerProfile.AcPower) == PowerProfile.AcPower,
                        performanceMode: effectiveMode,
                        activeDownloadCount: Math.Max(1, _activeSessions.Count),
                        targetWorkerCountProvider: () => ComputeDynamicTargetWorkers(item.Id),
                        enableResumeOverlapVerification: _settings.EnableResumeOverlapVerification,
                        sequentialMode: item.SequentialMode,
                        mirrorUrlsProvider: session.GetMirrorUrls);

                    await handler.DownloadAsync(context, ct).ConfigureAwait(false);
                    break;
                }
                catch (Exception dlEx) when (!ct.IsCancellationRequested && ShouldTryTlsImpersonation(session.GetUrl(), dlEx))
                {
                    await _repository.AppendLogAsync(
                        item.Id,
                        "Warning",
                        $"HTTP download blocked ({dlEx.Message}); retrying via curl-impersonate TLS profile ({_settings.TlsImpersonationProfile}).",
                        ct).ConfigureAwait(false);

                    var tlsResult = await _tlsImpersonationService!.DownloadAsync(
                        session.GetUrl(),
                        item.TempPath,
                        session.GetHeaders(),
                        session.GetCookies(),
                        DeserializeProxy(item.ProxyJson),
                        _settings.TlsImpersonationProfile,
                        ct).ConfigureAwait(false);

                    if (!tlsResult.Succeeded)
                    {
                        throw new IOException($"TLS impersonation fallback failed: {tlsResult.DiagnosticMessage}", dlEx);
                    }

                    item.TotalBytes = tlsResult.BytesDownloaded;
                    item.DownloadedBytes = tlsResult.BytesDownloaded;
                    item.SupportsRanges = false;
                    var completedChunk = new DownloadChunk
                    {
                        DownloadId = item.Id,
                        ChunkIndex = 0,
                        StartOffset = 0,
                        EndOffset = Math.Max(0, tlsResult.BytesDownloaded - 1),
                        CurrentOffset = tlsResult.BytesDownloaded,
                        State = ChunkState.Completed,
                        UpdatedAt = DateTimeOffset.UtcNow
                    };
                    session.Coordinator.InitializeSegments([completedChunk]);
                    await _repository.AppendLogAsync(item.Id, "Info", tlsResult.DiagnosticMessage, ct).ConfigureAwait(false);
                    break;
                }
                catch (RemoteResourceChangedException ex) when (remoteChangeAttempt == 0 && !ct.IsCancellationRequested)
                {
                    await _repository.AppendLogAsync(
                        item.Id,
                        "Warning",
                        $"Remote file changed ({ex.Message}); discarding partial file and restarting from byte 0.",
                        CancellationToken.None).ConfigureAwait(false);

                    TryDeleteFile(item.TempPath);
                    item.DownloadedBytes = 0;
                    item.TotalBytes = -1;
                    item.SupportsRanges = false;
                    item.ETag = null;
                    item.LastModified = null;
                    existingChunks = [];
                    await _repository.SaveChunksAsync(item.Id, existingChunks, CancellationToken.None).ConfigureAwait(false);
                    isFreshProbe = true;
                }
            }

            // Persist completed chunk state before atomic rename.
            if (item.SupportsRanges && item.TotalBytes > 0 && !session.Coordinator.AreAllCompleted())
            {
                throw new InvalidOperationException("Download finished with incomplete segments.");
            }

            item.DownloadedBytes = item.TotalBytes > 0 && session.Coordinator.AreAllCompleted()
                ? item.TotalBytes
                : session.Coordinator.GetDownloadedBytes();
            await _repository.SaveChunksAsync(item.Id, session.Coordinator.GetSnapshot(), CancellationToken.None).ConfigureAwait(false);

            var targetFinalPath = GetUniqueFinalPath(item.FinalPath, checkPartFile: false);
            item.FinalPath = targetFinalPath;
            item.Filename = Path.GetFileName(targetFinalPath);
            File.Move(item.TempPath, item.FinalPath, overwrite: true);

            if (!string.IsNullOrWhiteSpace(item.ExpectedHashValue) &&
                Enum.TryParse<HashAlgorithmType>(item.ExpectedHashAlgo, ignoreCase: true, out var algo))
            {
                item.Status = DownloadStatus.Verifying;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                await _repository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);

                var verify = await _hashVerifier.VerifyAsync(item.FinalPath, algo, item.ExpectedHashValue, null, ct)
                    .ConfigureAwait(false);
                item.ActualHashValue = verify.ActualHash;
                item.HashVerified = verify.IsMatch;

                if (!verify.IsMatch)
                {
                    DetachActiveSession(session);
                    item.Status = DownloadStatus.Failed;
                    item.ErrorMessage = $"Hash mismatch ({algo}): expected {verify.ExpectedHash}, got {verify.ActualHash}.";
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    await _repository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
                    await _repository.AppendLogAsync(item.Id, "Error", item.ErrorMessage, CancellationToken.None).ConfigureAwait(false);
                    return;
                }
            }

            if (item.TotalBytes < 0)
            {
                item.TotalBytes = item.DownloadedBytes;
            }

            if (_postProcessor is not null &&
                (_settings.ScanWithWindowsDefender ||
                 _settings.AutoExtractArchives ||
                 _settings.AutoConvertMedia ||
                 _settings.CustomPostProcessRules.Any(static r => r.IsEnabled) ||
                 !string.IsNullOrWhiteSpace(_settings.AutoMoveCompletedDirectory)))
            {
                item.Status = DownloadStatus.PostProcessing;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                await _repository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);

                var ppOptions = new PostProcessOptions(
                    _settings.AutoExtractArchives,
                    _settings.ScanWithWindowsDefender,
                    _settings.AutoMoveCompletedDirectory,
                    PostCompletionAction.None,
                    _settings.AutoConvertMedia,
                    _settings.AutoConvertVideoFormat,
                    _settings.AutoConvertAudioFormat,
                    _settings.AutoConvertOverwriteOriginal,
                    _settings.CustomPostProcessRules);

                var ppResult = await _postProcessor.ExecuteAsync(item, ppOptions, ct).ConfigureAwait(false);
                if (ppResult.VirusScanClean == false)
                {
                    DetachActiveSession(session);
                    item.Status = DownloadStatus.Failed;
                    item.ErrorMessage = ppResult.DiagnosticMessage ?? "Windows Defender flagged the downloaded file.";
                    item.UpdatedAt = DateTimeOffset.UtcNow;
                    await _repository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
                    await _repository.AppendLogAsync(item.Id, "Error", item.ErrorMessage, CancellationToken.None).ConfigureAwait(false);
                    return;
                }

                if (!string.IsNullOrWhiteSpace(ppResult.FinalPathAfterMove) &&
                    !string.Equals(ppResult.FinalPathAfterMove, item.FinalPath, StringComparison.OrdinalIgnoreCase))
                {
                    item.FinalPath = ppResult.FinalPathAfterMove;
                    item.Filename = Path.GetFileName(ppResult.FinalPathAfterMove);
                    if (File.Exists(item.FinalPath))
                    {
                        var newLen = new FileInfo(item.FinalPath).Length;
                        if (newLen > 0)
                        {
                            item.TotalBytes = newLen;
                            item.DownloadedBytes = newLen;
                        }
                    }

                    await _repository.AppendLogAsync(item.Id, "Info", $"Post-processed path: {item.FinalPath}", CancellationToken.None)
                        .ConfigureAwait(false);
                }

                if (ppResult.Converted && !string.IsNullOrWhiteSpace(ppResult.ConvertedFilePath))
                {
                    await _repository.AppendLogAsync(
                        item.Id,
                        "Info",
                        $"Auto-converted media ({(_settings.AutoConvertOverwriteOriginal ? "overwrite" : "copy")}): {ppResult.ConvertedFilePath}",
                        CancellationToken.None).ConfigureAwait(false);
                }
                else if (_settings.AutoConvertMedia && !string.IsNullOrWhiteSpace(ppResult.DiagnosticMessage))
                {
                    await _repository.AppendLogAsync(item.Id, "Warning", ppResult.DiagnosticMessage, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                if (ppResult.Extracted && !string.IsNullOrWhiteSpace(ppResult.ExtractedDirectory))
                {
                    await _repository.AppendLogAsync(item.Id, "Info", $"Extracted to: {ppResult.ExtractedDirectory}", CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }

            DetachActiveSession(session);
            _networkInterruptedDownloadIds.TryRemove(item.Id, out _);
            _deferredNetworkRetries.TryRemove(item.Id, out _);
            item.Status = DownloadStatus.Completed;
            item.CompletedAt = DateTimeOffset.UtcNow;
            item.UpdatedAt = item.CompletedAt.Value;
            await _repository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
            await _repository.AppendLogAsync(item.Id, "Info", $"Completed: {item.FinalPath}", CancellationToken.None).ConfigureAwait(false);
            TaskStateChanged?.Invoke(this, item.Id);
        }
        catch (OperationCanceledException)
        {
            DetachActiveSession(session);
            session.Coordinator.RequeueActiveAsPending();
            item.DownloadedBytes = item.TotalBytes > 0 && session.Coordinator.AreAllCompleted()
                ? item.TotalBytes
                : session.Coordinator.GetDownloadedBytes();
            item.Status = session.RequestedStopStatus ?? DownloadStatus.Paused;
            item.UpdatedAt = DateTimeOffset.UtcNow;

            if (!_deletedDownloadIds.ContainsKey(item.Id))
            {
                try
                {
                    await _repository.SaveChunksAsync(item.Id, session.Coordinator.GetSnapshot(), CancellationToken.None).ConfigureAwait(false);
                    await _repository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
                    await _repository.AppendLogAsync(item.Id, "Info", $"Download {item.Status} at {item.DownloadedBytes} bytes.", CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch (Exception dbEx)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(dbEx, "Skipping pause DB persistence for {DownloadId} (removed concurrently).", item.Id);
                    }
                }
            }

            TaskStateChanged?.Invoke(this, item.Id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Download {DownloadId} failed.", item.Id);
            DetachActiveSession(session);
            session.Coordinator.RequeueActiveAsPending();
            item.DownloadedBytes = item.TotalBytes > 0 && session.Coordinator.AreAllCompleted()
                ? item.TotalBytes
                : session.Coordinator.GetDownloadedBytes();
            item.Status = DownloadStatus.Failed;
            item.ErrorMessage = ex.Message;
            item.RetryCount++;
            item.UpdatedAt = DateTimeOffset.UtcNow;

            if (_settings.AutoReconnectOnNetworkDrop && IsTransientNetworkException(ex))
            {
                _networkInterruptedDownloadIds.TryAdd(item.Id, 0);
                var effectiveMode = _ecoPowerService?.ResolveEffectiveMode(item.TotalBytes) ?? _settings.PerformanceMode;
                if (effectiveMode == DownloadPerformanceMode.Heavy24x7)
                {
                    ScheduleDeferredMarathonRetry(item.Id);
                }
            }

            if (!_deletedDownloadIds.ContainsKey(item.Id))
            {
                try
                {
                    await _repository.SaveChunksAsync(item.Id, session.Coordinator.GetSnapshot(), CancellationToken.None).ConfigureAwait(false);
                    await _repository.UpsertAsync(item, CancellationToken.None).ConfigureAwait(false);
                    await _repository.AppendLogAsync(item.Id, "Error", ex.Message, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception dbEx)
                {
                    if (_logger.IsEnabled(LogLevel.Debug))
                    {
                        _logger.LogDebug(dbEx, "Skipping failure DB persistence for {DownloadId} (removed concurrently).", item.Id);
                    }
                }
            }

            TaskStateChanged?.Invoke(this, item.Id);
        }
        finally
        {
            DetachActiveSession(session);
            session.Dispose();
            if (session.RunTask is not null)
            {
                _sessionLifecycleTasks.TryRemove(new KeyValuePair<string, Task>(item.Id, session.RunTask));
            }

            EmitSnapshot();
            StopMonitorLoopIfIdle();
        }
    }

    private static bool IsTransientNetworkException(Exception ex)
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException or IOException or SocketException or TimeoutException)
            {
                return true;
            }
        }

        return false;
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (!e.IsAvailable || !_settings.AutoReconnectOnNetworkDrop || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_networkInterruptedDownloadIds.IsEmpty)
        {
            return;
        }

        var ids = _networkInterruptedDownloadIds.Keys.ToList();
        _ = Task.Run(async () =>
        {
            foreach (var id in ids)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    break;
                }

                if (_networkInterruptedDownloadIds.TryRemove(id, out _))
                {
                    try
                    {
                        await ResumeAsync(id, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Auto-resume on network reconnect failed for {DownloadId}", id);
                    }
                }
            }
        });
    }

    public async Task<int> RetryDeferredNetworkFailuresAsync(CancellationToken ct = default)
    {
        if (_deferredNetworkRetries.IsEmpty || Volatile.Read(ref _disposed) != 0)
        {
            return 0;
        }

        var now = DateTimeOffset.UtcNow;
        var retried = 0;
        foreach (var (id, entry) in _deferredNetworkRetries.ToArray())
        {
            ct.ThrowIfCancellationRequested();
            if (entry.NextRetryUtc > now)
            {
                continue;
            }

            if (_deferredNetworkRetries.TryRemove(id, out _))
            {
                try
                {
                    var item = await _repository.GetByIdAsync(id, ct).ConfigureAwait(false);
                    if (item is not null && item.Status == DownloadStatus.Failed)
                    {
                        await ResumeAsync(id, ct).ConfigureAwait(false);
                        retried++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Deferred Marathon retry failed for {DownloadId}.", id);
                }
            }
        }

        return retried;
    }

    private void ScheduleDeferredMarathonRetry(string downloadId)
    {
        var nextAttempt = _deferredNetworkRetries.TryGetValue(downloadId, out var prev) ? prev.Attempt + 1 : 1;
        if (nextAttempt > 24)
        {
            return;
        }

        var delaySeconds = nextAttempt switch
        {
            1 => 60,
            2 => 180,
            3 => 300,
            _ => 900
        };
        _deferredNetworkRetries[downloadId] = (DateTimeOffset.UtcNow.AddSeconds(delaySeconds), nextAttempt);
    }

    internal static bool HasSufficientDiskSpace(
        string directoryPath,
        long remainingBytes,
        long minFreeReserveBytes,
        out long availableFreeBytes)
    {
        availableFreeBytes = long.MaxValue;
        if (remainingBytes <= 0 && minFreeReserveBytes <= 0)
        {
            return true;
        }

        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(directoryPath));
            if (string.IsNullOrWhiteSpace(root))
            {
                return true;
            }

            var drive = new DriveInfo(root);
            if (!drive.IsReady)
            {
                return true;
            }

            availableFreeBytes = drive.AvailableFreeSpace;
            return availableFreeBytes >= remainingBytes + Math.Max(0L, minFreeReserveBytes);
        }
        catch (Exception)
        {
            return true;
        }
    }

    private void DetachActiveSession(ActiveSession session)
    {
        if (_completedWorkStealCounts.Count > 512)
        {
            _completedWorkStealCounts.Clear();
        }

        _completedWorkStealCounts[session.Item.Id] = session.Coordinator.WorkStealCount;
        _bandwidthLimiter.RemoveDownloadLimit(session.Item.Id);
        if (_activeSessions.TryRemove(session.Item.Id, out _))
        {
            _ecoPowerService?.SetActiveDownloadCount(_activeSessions.Count);
        }
    }

    private void EnsureMonitorLoopRunning()
    {
        lock (_timerLock)
        {
            if (_idleLoopTask is not null && !_idleLoopTask.IsCompleted)
            {
                return;
            }

            _idleLoopCts?.Dispose();
            _idleLoopCts = new CancellationTokenSource();
            var ct = _idleLoopCts.Token;
            _idleLoopTask = Task.Run(() => MonitorLoopAsync(ct), CancellationToken.None);
        }
    }

    private void StopMonitorLoopIfIdle()
    {
        if (!_activeSessions.IsEmpty)
        {
            return;
        }

        lock (_timerLock)
        {
            if (_activeSessions.IsEmpty && _idleLoopCts is not null)
            {
                _idleLoopCts.Cancel();
            }
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        var currentIntervalMs = _ecoPowerService?.CurrentPolicy.UiRefreshIntervalMs ?? 300;
        var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(currentIntervalMs));
        var lastCheckpoint = Stopwatch.GetTimestamp();

        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_activeSessions.IsEmpty)
                {
                    break;
                }

                var desiredIntervalMs = _ecoPowerService?.CurrentPolicy.UiRefreshIntervalMs ?? 300;
                if (desiredIntervalMs != currentIntervalMs)
                {
                    timer.Dispose();
                    currentIntervalMs = desiredIntervalMs;
                    timer = new PeriodicTimer(TimeSpan.FromMilliseconds(currentIntervalMs));
                }

                EmitSnapshot();

                var resolvedMode = _ecoPowerService?.ResolveEffectiveMode() ?? _settings.PerformanceMode;
                var checkpointIntervalMs = resolvedMode == DownloadPerformanceMode.Heavy24x7
                    ? Math.Max(_settings.ChunkCheckpointIntervalMs, 5000)
                    : resolvedMode == DownloadPerformanceMode.Eco || _settings.LowImpactPerformanceMode
                        ? Math.Max(_settings.ChunkCheckpointIntervalMs, 4000)
                        : _activeSessions.Count > 1
                            ? Math.Max(_settings.ChunkCheckpointIntervalMs, 3000)
                            : _settings.ChunkCheckpointIntervalMs;
                if (Stopwatch.GetElapsedTime(lastCheckpoint).TotalMilliseconds >= checkpointIntervalMs)
                {
                    lastCheckpoint = Stopwatch.GetTimestamp();
                    foreach (var session in _activeSessions.Values)
                    {
                        var status = session.Item.Status;
                        if (status != DownloadStatus.Downloading ||
                            !_activeSessions.ContainsKey(session.Item.Id) ||
                            _deletedDownloadIds.ContainsKey(session.Item.Id))
                        {
                            continue;
                        }

                        var downloaded = session.Coordinator.GetDownloadedBytes();
                        if (downloaded == session.LastCheckpointedBytes)
                        {
                            continue;
                        }

                        try
                        {
                            var chunks = session.Coordinator.GetSnapshot();
                            await _repository.SaveChunksAsync(session.Item.Id, chunks, ct).ConfigureAwait(false);
                            if (session.Item.Status == DownloadStatus.Downloading &&
                                _activeSessions.ContainsKey(session.Item.Id) &&
                                !_deletedDownloadIds.ContainsKey(session.Item.Id))
                            {
                                await _repository.UpdateProgressAsync(session.Item.Id, downloaded, DownloadStatus.Downloading, ct)
                                    .ConfigureAwait(false);
                                session.LastCheckpointedBytes = downloaded;
                            }
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            if (_logger.IsEnabled(LogLevel.Debug))
                            {
                                _logger.LogDebug(ex, "Skipping transient checkpoint error for {DownloadId}.", session.Item.Id);
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on idle shutdown.
        }
        finally
        {
            timer.Dispose();
        }
    }

    private void EmitSnapshot()
    {
        var snapshots = GetActiveSnapshots();
        var aggregateSpeed = snapshots.Sum(static s => s.SpeedBytesPerSecond);
        SnapshotUpdated?.Invoke(this, new EngineSnapshot(snapshots.Count, aggregateSpeed, snapshots));
    }

    private IDownloadProtocolHandler ResolveHandler(Uri uri)
    {
        foreach (var handler in _protocolHandlers)
        {
            if (handler.CanHandle(uri))
            {
                return handler;
            }
        }

        throw new NotSupportedException($"No protocol handler registered for URI scheme '{uri.Scheme}'.");
    }

    private static DownloadRequest BuildProbeRequest(DownloadItem item, ActiveSession session) =>
        new()
        {
            Url = session.GetUrl(),
            SaveDirectory = item.SaveDirectory,
            Filename = Protocols.HttpProtocolHandler.IsGenericOrExtensionlessName(item.Filename)
                ? null
                : item.Filename,
            QueueId = item.QueueId,
            Category = item.Category,
            MaxConnections = item.MaxConnections,
            SpeedLimitBps = item.SpeedLimitBps,
            Headers = session.GetHeaders(),
            Cookies = session.GetCookies(),
            Auth = DeserializeAuth(item.AuthPayload),
            Proxy = DeserializeProxy(item.ProxyJson)
        };

    private static Dictionary<string, string>? DeserializeHeaders(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(json);

    private static AuthConfig? DeserializeAuth(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<AuthConfig>(json);

    private static ProxyConfig? DeserializeProxy(string? json) =>
        string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<ProxyConfig>(json);

    private static string SanitizeLeafFilename(string? candidate)
    {
        var leaf = string.IsNullOrWhiteSpace(candidate)
            ? string.Empty
            : Path.GetFileName(candidate.Trim().Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(leaf.Where(c => !invalid.Contains(c)).ToArray()).Trim().Trim('.');
        return string.IsNullOrWhiteSpace(cleaned) ? "download.bin" : cleaned;
    }

    private static string EnsurePathInsideDirectory(string baseDir, string candidatePath)
    {
        var fullBase = Path.GetFullPath(baseDir);
        var prefix = fullBase.EndsWith(Path.DirectorySeparatorChar)
            ? fullBase
            : fullBase + Path.DirectorySeparatorChar;
        var fullCandidate = Path.GetFullPath(candidatePath);

        if (!fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            var safeLeaf = SanitizeLeafFilename(Path.GetFileName(fullCandidate));
            return Path.Combine(fullBase, safeLeaf);
        }

        return fullCandidate;
    }

    private static string GetUniqueFinalPath(string desiredPath, bool checkPartFile = true)
    {
        if (!File.Exists(desiredPath) && (!checkPartFile || !File.Exists(desiredPath + ".jdi.part")))
        {
            return desiredPath;
        }

        var dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        var stem = Path.GetFileNameWithoutExtension(desiredPath);
        var ext = Path.GetExtension(desiredPath);

        for (var i = 1; i < 10_000; i++)
        {
            var candidate = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(candidate) && (!checkPartFile || !File.Exists(candidate + ".jdi.part")))
            {
                return candidate;
            }
        }

        return desiredPath;
    }

    internal int ComputeDynamicTargetWorkers(string downloadId)
    {
        if (!_activeSessions.TryGetValue(downloadId, out var session))
        {
            return 1;
        }

        var item = session.Item;
        if (!item.SupportsRanges)
        {
            return 1;
        }

        var effectiveMode = _ecoPowerService?.ResolveEffectiveMode(item.TotalBytes) ?? _settings.PerformanceMode;
        var effectivePolicy = _ecoPowerService?.GetEffectivePolicy(item.MaxConnections);
        var requested = effectivePolicy?.MaxConnectionsPerFile ?? item.MaxConnections;
        var isAcPower = (_ecoPowerService?.CurrentProfile ?? PowerProfile.AcPower) == PowerProfile.AcPower;
        var lowImpact = _settings.LowImpactPerformanceMode || effectiveMode == DownloadPerformanceMode.Eco;
        var turboAutoScale = _settings.EnableTurboAutoScaling && effectiveMode == DownloadPerformanceMode.Turbo;

        var activeList = _activeSessions.Values
            .Where(static s => s.Item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Queued)
            .ToArray();

        if (activeList.Length <= 1)
        {
            return Protocols.HttpProtocolHandler.ComputeEffectiveWorkerCount(
                requested,
                item.TotalBytes,
                item.SupportsRanges,
                turboAutoScale,
                lowImpact,
                isAcPower,
                effectiveMode,
                activeDownloadCount: 1);
        }

        var leadSession = SelectLeadSession(activeList);
        var isLead = leadSession is null || string.Equals(leadSession.Item.Id, downloadId, StringComparison.Ordinal);
        if (isLead)
        {
            // Lead File Priority Boost: dedicate full mode socket budget to finish the closest file at peak speed.
            return Protocols.HttpProtocolHandler.ComputeEffectiveWorkerCount(
                requested,
                item.TotalBytes,
                item.SupportsRanges,
                turboAutoScale,
                lowImpact,
                isAcPower,
                effectiveMode,
                activeDownloadCount: 1);
        }

        // Secondary concurrent files run in warm-standby mode so they don't starve the Lead File or trigger host 429s.
        var leadHost = TryExtractHost(leadSession!.GetUrl());
        var myHost = TryExtractHost(session.GetUrl());
        var sameHost = !string.IsNullOrEmpty(leadHost) &&
                       string.Equals(leadHost, myHost, StringComparison.OrdinalIgnoreCase);

        return SelectSecondaryWorkerCount(effectiveMode, sameHost);
    }

    internal static int SelectSecondaryWorkerCount(DownloadPerformanceMode mode, bool sameHostAsLead) =>
        mode switch
        {
            DownloadPerformanceMode.Eco => 2,
            DownloadPerformanceMode.Heavy24x7 => sameHostAsLead ? 2 : 4,
            _ => sameHostAsLead ? 2 : 4
        };

    internal static string? SelectLeadDownloadId(
        IReadOnlyList<(string Id, long DownloadedBytes, long TotalBytes, DateTimeOffset StartedOrCreated)> candidates)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        string? bestId = null;
        double bestProgress = -1.0;
        DateTimeOffset bestTime = DateTimeOffset.MaxValue;

        foreach (var c in candidates)
        {
            var progress = c.TotalBytes > 0
                ? Math.Clamp((double)c.DownloadedBytes / c.TotalBytes, 0.0, 1.0)
                : 0.0;

            // Favor the file closest to finishing (by > 2% margin so jitter doesn't cause thrashing),
            // otherwise break ties by earliest start/creation time (FIFO).
            var clearlyAhead = progress > bestProgress + 0.02;
            var tiedAndEarlier = Math.Abs(progress - bestProgress) <= 0.02 && c.StartedOrCreated < bestTime;
            if (bestId is null || clearlyAhead || tiedAndEarlier)
            {
                bestId = c.Id;
                bestProgress = progress;
                bestTime = c.StartedOrCreated;
            }
        }

        return bestId;
    }

    private static ActiveSession? SelectLeadSession(ActiveSession[] activeSessions)
    {
        if (activeSessions.Length == 0)
        {
            return null;
        }

        var candidates = new (string Id, long DownloadedBytes, long TotalBytes, DateTimeOffset StartedOrCreated)[activeSessions.Length];
        for (var i = 0; i < activeSessions.Length; i++)
        {
            var s = activeSessions[i];
            candidates[i] = (
                s.Item.Id,
                s.Coordinator.GetDownloadedBytes(),
                s.Item.TotalBytes,
                s.Item.StartedAt ?? s.Item.CreatedAt);
        }

        var leadId = SelectLeadDownloadId(candidates);
        return activeSessions.FirstOrDefault(s => string.Equals(s.Item.Id, leadId, StringComparison.Ordinal));
    }

    private static string TryExtractHost(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : string.Empty;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ignore cleanup failure for locked external files.
        }
    }

    private static Task TryDeleteFileWithRetryAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return Task.CompletedTask;
        }

        return Task.Run(async () =>
        {
            for (var attempt = 0; attempt < 6; attempt++)
            {
                try
                {
                    if (!File.Exists(path))
                    {
                        return;
                    }

                    File.Delete(path);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (attempt == 5)
                    {
                        return;
                    }

                    await Task.Delay(120 * (attempt + 1)).ConfigureAwait(false);
                }
            }
        });
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
        _networkInterruptedDownloadIds.Clear();

        foreach (var session in _activeSessions.Values)
        {
            session.RequestedStopStatus = DownloadStatus.Paused;
            await session.CancelAsync().ConfigureAwait(false);
        }

        var pendingTasks = _activeSessions.Values
            .Select(static s => s.RunTask)
            .Where(static t => t is not null)
            .Cast<Task>()
            .ToArray();

        if (pendingTasks.Length > 0)
        {
            try
            {
                await Task.WhenAll(pendingTasks).ConfigureAwait(false);
            }
            catch
            {
                // Best effort on shutdown.
            }
        }

        CancellationTokenSource? loopCts;
        Task? loopTask;
        lock (_timerLock)
        {
            loopCts = _idleLoopCts;
            loopTask = _idleLoopTask;
            _idleLoopCts = null;
            _idleLoopTask = null;
        }

        if (loopCts is not null)
        {
            await loopCts.CancelAsync().ConfigureAwait(false);
            if (loopTask is not null)
            {
                try
                {
                    await loopTask.ConfigureAwait(false);
                }
                catch
                {
                    // Expected on dispose.
                }
            }

            loopCts.Dispose();
        }
    }

    private bool ShouldTryTlsImpersonation(string url, Exception ex)
    {
        if (_tlsImpersonationService is not { IsAvailable: true })
        {
            return false;
        }

        var enabled = _settings.EnableTlsImpersonationFallback;
        if (!enabled && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            enabled = _siteRulesService?.Match(uri)?.UseTlsImpersonation == true;
        }

        if (!enabled)
        {
            return false;
        }

        var msg = ex.Message ?? string.Empty;
        return msg.Contains("403", StringComparison.Ordinal) ||
               msg.Contains("412", StringComparison.Ordinal) ||
               msg.Contains("Forbidden", StringComparison.OrdinalIgnoreCase);
    }

    private static List<string> DeserializeMirrorUrls(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private sealed class ActiveSession : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        private readonly object _sourceLock = new();
        private string _currentUrl;
        private IReadOnlyDictionary<string, string>? _headers;
        private string? _cookies;
        private long _speedSampleBytes;
        private long _lastSampleTimestamp = Stopwatch.GetTimestamp();
        private double _smoothedSpeed;

        private IReadOnlyList<string> _mirrorUrls;

        public ActiveSession(DownloadItem item)
        {
            Item = item;
            _currentUrl = item.Url;
            _headers = DeserializeHeaders(item.HeadersJson);
            _cookies = item.CookiesJson;
            _mirrorUrls = DeserializeMirrorUrls(item.MirrorUrlsJson);
        }

        public DownloadItem Item { get; }
        public SegmentCoordinator Coordinator { get; } = new();
        public CancellationToken Token => _cts.Token;
        public Task? RunTask { get; set; }
        public DownloadStatus? RequestedStopStatus { get; set; }
        public long LastCheckpointedBytes { get; set; } = -1;

        public void AddSpeedSampleBytes(int bytes) => Interlocked.Add(ref _speedSampleBytes, bytes);

        public string GetUrl()
        {
            lock (_sourceLock)
            {
                return _currentUrl;
            }
        }

        public IReadOnlyDictionary<string, string>? GetHeaders()
        {
            lock (_sourceLock)
            {
                return _headers;
            }
        }

        public string? GetCookies()
        {
            lock (_sourceLock)
            {
                return _cookies;
            }
        }

        public IReadOnlyList<string> GetMirrorUrls()
        {
            lock (_sourceLock)
            {
                return _mirrorUrls;
            }
        }

        public void UpdateMirrorUrls(IReadOnlyList<string> mirrorUrls)
        {
            lock (_sourceLock)
            {
                _mirrorUrls = mirrorUrls;
            }
        }

        public void UpdateLiveSource(string newUrl, IReadOnlyDictionary<string, string>? headers, string? cookies)
        {
            lock (_sourceLock)
            {
                _currentUrl = newUrl;
                if (headers is not null)
                {
                    _headers = headers;
                }

                if (cookies is not null)
                {
                    _cookies = cookies;
                }
            }
        }

        private int _disposed;

        public Task CancelAsync()
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return Task.CompletedTask;
            }

            try
            {
                return _cts.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                return Task.CompletedTask;
            }
        }

        public DownloadProgressSnapshot BuildSnapshot()
        {
            var now = Stopwatch.GetTimestamp();
            var elapsed = Stopwatch.GetElapsedTime(_lastSampleTimestamp, now).TotalSeconds;
            if (elapsed >= 0.1)
            {
                var sampleBytes = Interlocked.Exchange(ref _speedSampleBytes, 0);
                var instant = sampleBytes / elapsed;
                _smoothedSpeed = _smoothedSpeed <= 0 ? instant : (_smoothedSpeed * 0.6) + (instant * 0.4);
                _lastSampleTimestamp = now;
            }

            var downloaded = Coordinator.GetDownloadedBytes();
            var chunks = Coordinator.GetSnapshot()
                .Select(static c => new ChunkSnapshot(c.ChunkIndex, c.StartOffset, c.EndOffset, c.CurrentOffset, c.State))
                .ToList();

            TimeSpan? eta = null;
            if (Item.TotalBytes > downloaded && _smoothedSpeed > 1)
            {
                eta = TimeSpan.FromSeconds((Item.TotalBytes - downloaded) / _smoothedSpeed);
            }

            return new DownloadProgressSnapshot(
                Item.Id,
                Item.Filename,
                Item.Status,
                Item.TotalBytes,
                downloaded,
                _smoothedSpeed,
                eta,
                Coordinator.ActiveWorkerCount,
                Coordinator.WorkStealCount,
                chunks,
                Item.ErrorMessage);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _cts.Dispose();
            }
        }
    }
}
