using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;
using MonoTorrent;
using MonoTorrent.Client;

namespace JustDownIt.Core.Torrent;

/// <summary>
/// Lazy-initialized BitTorrent &amp; Magnet client backed by <c>MonoTorrent</c>,
/// supporting selective file prioritization, upload bandwidth caps, and auto-stop share ratios.
/// </summary>
public sealed class MonoTorrentEngine : ITorrentEngine
{
    private readonly IDownloadRepository _downloadRepository;
    private readonly ILogger<MonoTorrentEngine> _logger;
    private readonly SemaphoreSlim _engineLock = new(1, 1);
    private readonly object _monitorLock = new();
    private readonly ConcurrentDictionary<string, ManagedTorrentSession> _sessions = new(StringComparer.Ordinal);

    private ClientEngine? _clientEngine;
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private int _disposed;

    public MonoTorrentEngine(
        IDownloadRepository downloadRepository,
        ILogger<MonoTorrentEngine> logger)
    {
        _downloadRepository = downloadRepository ?? throw new ArgumentNullException(nameof(downloadRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public event EventHandler<TorrentProgressSnapshot>? TorrentProgressUpdated;

    public bool IsEngineRunning => _clientEngine is not null && !_clientEngine.Disposed;

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var items = await _downloadRepository.GetAllAsync(ct).ConfigureAwait(false);
        foreach (var item in items)
        {
            if (item.Protocol == DownloadProtocol.Torrent &&
                item.Status is DownloadStatus.Downloading or DownloadStatus.Seeding or DownloadStatus.Probing or DownloadStatus.Verifying or DownloadStatus.PostProcessing)
            {
                item.Status = DownloadStatus.Paused;
                item.UpdatedAt = DateTimeOffset.UtcNow;
                await _downloadRepository.UpsertAsync(item, ct).ConfigureAwait(false);
            }
        }
    }

    public static double ComputeShareRatio(long downloadedBytes, long uploadedBytes)
    {
        if (downloadedBytes <= 0)
        {
            return 0.0;
        }

        return (double)Math.Max(0, uploadedBytes) / downloadedBytes;
    }

    public static bool ShouldStopSeeding(long downloadedBytes, long uploadedBytes, double? shareRatioLimit)
    {
        if (!shareRatioLimit.HasValue || shareRatioLimit.Value <= 0 || downloadedBytes <= 0)
        {
            return false;
        }

        return ComputeShareRatio(downloadedBytes, uploadedBytes) >= shareRatioLimit.Value;
    }

    public async Task<TorrentMetadata> InspectAsync(string sourcePathOrMagnet, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePathOrMagnet);
        var trimmed = sourcePathOrMagnet.Trim();

        if (trimmed.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            if (!MagnetLink.TryParse(trimmed, out var magnet) || magnet is null)
            {
                throw new ArgumentException("Invalid magnet URI.", nameof(sourcePathOrMagnet));
            }

            var hex = magnet.InfoHashes.V1OrV2.ToHex();
            return new TorrentMetadata(
                Source: trimmed,
                IsMagnet: true,
                Name: string.IsNullOrWhiteSpace(magnet.Name) ? $"Magnet ({hex[..8]})" : magnet.Name,
                InfoHash: hex,
                TotalBytes: -1,
                Files: []);
        }

        var fullPath = Path.GetFullPath(trimmed);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Torrent file not found.", fullPath);
        }

        var torrent = await MonoTorrent.Torrent.LoadAsync(fullPath).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var files = new List<TorrentFileEntry>(torrent.Files.Count);
        for (var i = 0; i < torrent.Files.Count; i++)
        {
            var f = torrent.Files[i];
            files.Add(new TorrentFileEntry(i, f.Path, f.Length, Selected: true, TorrentFilePriority.Normal, 0.0));
        }

        return new TorrentMetadata(
            Source: fullPath,
            IsMagnet: false,
            Name: torrent.Name,
            InfoHash: torrent.InfoHashes.V1OrV2.ToHex(),
            TotalBytes: files.Sum(static f => f.LengthBytes),
            Files: files);
    }

    public async Task<TorrentMetadata> InspectMagnetMetadataAsync(
        string magnetUri,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(magnetUri);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var trimmed = magnetUri.Trim();
        if (!trimmed.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return await InspectAsync(trimmed, ct).ConfigureAwait(false);
        }

        if (!MagnetLink.TryParse(trimmed, out var magnet) || magnet is null)
        {
            throw new ArgumentException("Invalid magnet URI.", nameof(magnetUri));
        }

        var hex = magnet.InfoHashes.V1OrV2.ToHex();
        var cachedTorrentPath = GetCachedMetadataPath(hex);
        if (File.Exists(cachedTorrentPath))
        {
            var cached = await MonoTorrent.Torrent.LoadAsync(cachedTorrentPath).ConfigureAwait(false);
            return BuildMetadataFromTorrent(trimmed, cached, isMagnet: true);
        }

        statusProgress?.Report("Connecting to DHT & peers to fetch file list...");
        var engine = await EnsureEngineAsync(ct).ConfigureAwait(false);
        var rawBytes = await engine.DownloadMetadataAsync(magnet, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var parsed = MonoTorrent.Torrent.Load(rawBytes.Span);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachedTorrentPath)!);
            await File.WriteAllBytesAsync(cachedTorrentPath, rawBytes.ToArray(), ct).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Best-effort metadata cache write.
        }

        statusProgress?.Report($"Loaded {parsed.Files.Count} file(s).");
        return BuildMetadataFromTorrent(trimmed, parsed, isMagnet: true);
    }

    public async Task<IReadOnlyList<TorrentFileEntry>> GetTorrentFilesAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        if (_sessions.TryGetValue(downloadId, out var session) && session.Manager.Files.Count > 0)
        {
            var liveFiles = new List<TorrentFileEntry>(session.Manager.Files.Count);
            for (var i = 0; i < session.Manager.Files.Count; i++)
            {
                var f = session.Manager.Files[i];
                var prio = MapFromMonoPriority(f.Priority);
                var pct = Math.Clamp(f.BitField.PercentComplete, 0.0, 100.0);
                liveFiles.Add(new TorrentFileEntry(
                    i,
                    f.Path,
                    f.Length,
                    Selected: prio != TorrentFilePriority.DoNotDownload,
                    Priority: prio,
                    ProgressPercent: pct));
            }

            return liveFiles;
        }

        var item = await _downloadRepository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
        if (item is null || item.Protocol != DownloadProtocol.Torrent)
        {
            return [];
        }

        var selectedSet = ParseSelectedIndices(item.TorrentSelectedFilesJson);
        string? torrentPath = null;
        if (!string.IsNullOrWhiteSpace(item.Url) && File.Exists(item.Url))
        {
            torrentPath = item.Url;
        }
        else if (!string.IsNullOrWhiteSpace(item.TorrentInfoHash))
        {
            var cached = GetCachedMetadataPath(item.TorrentInfoHash);
            if (File.Exists(cached))
            {
                torrentPath = cached;
            }
        }

        if (string.IsNullOrWhiteSpace(torrentPath))
        {
            return [];
        }

        var loaded = await MonoTorrent.Torrent.LoadAsync(torrentPath).ConfigureAwait(false);
        var entries = new List<TorrentFileEntry>(loaded.Files.Count);
        for (var i = 0; i < loaded.Files.Count; i++)
        {
            var f = loaded.Files[i];
            var isSelected = selectedSet is null || selectedSet.Contains(i);
            entries.Add(new TorrentFileEntry(
                i,
                f.Path,
                f.Length,
                Selected: isSelected,
                Priority: isSelected ? TorrentFilePriority.Normal : TorrentFilePriority.DoNotDownload,
                ProgressPercent: item.Status == DownloadStatus.Completed && isSelected ? 100.0 : 0.0));
        }

        return entries;
    }

    public async Task UpdateTorrentFileSelectionAsync(
        string downloadId,
        IReadOnlyDictionary<int, TorrentFilePriority> filePriorities,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(filePriorities);

        var selectedIndices = filePriorities
            .Where(static kv => kv.Value != TorrentFilePriority.DoNotDownload)
            .Select(static kv => kv.Key)
            .OrderBy(static i => i)
            .ToArray();

        if (_sessions.TryGetValue(downloadId, out var session) && session.Manager.Files.Count > 0)
        {
            for (var i = 0; i < session.Manager.Files.Count; i++)
            {
                var target = filePriorities.TryGetValue(i, out var p)
                    ? MapToMonoPriority(p)
                    : Priority.DoNotDownload;
                await session.Manager.SetFilePriorityAsync(session.Manager.Files[i], target).ConfigureAwait(false);
            }

            session.Item.TorrentSelectedFilesJson = JsonSerializer.Serialize(selectedIndices);
            session.Item.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(session.Item, ct).ConfigureAwait(false);
            return;
        }

        var item = await _downloadRepository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
        if (item is not null && item.Protocol == DownloadProtocol.Torrent)
        {
            item.TorrentSelectedFilesJson = JsonSerializer.Serialize(selectedIndices);
            item.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(item, ct).ConfigureAwait(false);
        }
    }

    private static TorrentMetadata BuildMetadataFromTorrent(string source, MonoTorrent.Torrent torrent, bool isMagnet)
    {
        var files = new List<TorrentFileEntry>(torrent.Files.Count);
        for (var i = 0; i < torrent.Files.Count; i++)
        {
            var f = torrent.Files[i];
            files.Add(new TorrentFileEntry(i, f.Path, f.Length, Selected: true, TorrentFilePriority.Normal, 0.0));
        }

        return new TorrentMetadata(
            Source: source,
            IsMagnet: isMagnet,
            Name: torrent.Name,
            InfoHash: torrent.InfoHashes.V1OrV2.ToHex(),
            TotalBytes: files.Sum(static f => f.LengthBytes),
            Files: files);
    }

    private static string GetCachedMetadataPath(string infoHashHex) =>
        Path.Combine(AppPaths.GetBaseDirectory(), "torrent-cache", "metadata", $"{infoHashHex.ToLowerInvariant()}.torrent");

    private static HashSet<int>? ParseSelectedIndices(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<int[]>(json)?.ToHashSet();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Priority MapToMonoPriority(TorrentFilePriority priority) => priority switch
    {
        TorrentFilePriority.DoNotDownload => Priority.DoNotDownload,
        TorrentFilePriority.Low => Priority.Low,
        TorrentFilePriority.High => Priority.High,
        _ => Priority.Normal
    };

    private static TorrentFilePriority MapFromMonoPriority(Priority priority) => priority switch
    {
        Priority.DoNotDownload => TorrentFilePriority.DoNotDownload,
        Priority.Lowest or Priority.Low => TorrentFilePriority.Low,
        Priority.High or Priority.Highest or Priority.Immediate => TorrentFilePriority.High,
        _ => TorrentFilePriority.Normal
    };

    public async Task<DownloadItem> StartTorrentAsync(TorrentStartRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var metadata = await InspectAsync(request.SourcePathOrMagnet, ct).ConfigureAwait(false);
        var saveDir = Path.GetFullPath(request.SaveDirectory);
        Directory.CreateDirectory(saveDir);

        var now = DateTimeOffset.UtcNow;
        var item = new DownloadItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Url = request.SourcePathOrMagnet.Trim(),
            OriginalUrl = request.SourcePathOrMagnet.Trim(),
            Filename = metadata.Name,
            SaveDirectory = saveDir,
            FinalPath = Path.Combine(saveDir, metadata.Name),
            TempPath = saveDir,
            Protocol = DownloadProtocol.Torrent,
            Status = DownloadStatus.Downloading,
            Category = "Torrents",
            QueueId = string.IsNullOrWhiteSpace(request.QueueId) ? "main" : request.QueueId,
            TotalBytes = metadata.TotalBytes,
            TorrentInfoHash = metadata.InfoHash,
            TorrentSelectedFilesJson = request.SelectedFileIndices is not null
                ? JsonSerializer.Serialize(request.SelectedFileIndices)
                : null,
            ShareRatioLimit = request.ShareRatioLimit,
            UploadLimitBps = Math.Max(0, request.UploadLimitBytesPerSecond),
            CreatedAt = now,
            StartedAt = now,
            UpdatedAt = now
        };

        await _downloadRepository.UpsertAsync(item, ct).ConfigureAwait(false);

        var engine = await EnsureEngineAsync(ct).ConfigureAwait(false);
        var torrentSettings = new TorrentSettingsBuilder
        {
            MaximumUploadRate = (int)Math.Clamp(request.UploadLimitBytesPerSecond, 0, int.MaxValue),
            AllowDht = true,
            AllowPeerExchange = true
        }.ToSettings();

        TorrentManager manager;
        var cachedMagnetMetaPath = metadata.IsMagnet ? GetCachedMetadataPath(metadata.InfoHash) : null;
        if (metadata.IsMagnet && !string.IsNullOrWhiteSpace(cachedMagnetMetaPath) && File.Exists(cachedMagnetMetaPath))
        {
            var cachedTorrent = await MonoTorrent.Torrent.LoadAsync(cachedMagnetMetaPath).ConfigureAwait(false);
            manager = request.SequentialDownload
                ? await engine.AddStreamingAsync(cachedTorrent, saveDir, torrentSettings).ConfigureAwait(false)
                : await engine.AddAsync(cachedTorrent, saveDir, torrentSettings).ConfigureAwait(false);
        }
        else if (metadata.IsMagnet)
        {
            var magnet = MagnetLink.Parse(metadata.Source);
            manager = request.SequentialDownload
                ? await engine.AddStreamingAsync(magnet, saveDir, torrentSettings).ConfigureAwait(false)
                : await engine.AddAsync(magnet, saveDir, torrentSettings).ConfigureAwait(false);
        }
        else
        {
            var torrent = await MonoTorrent.Torrent.LoadAsync(metadata.Source).ConfigureAwait(false);
            manager = request.SequentialDownload
                ? await engine.AddStreamingAsync(torrent, saveDir, torrentSettings).ConfigureAwait(false)
                : await engine.AddAsync(torrent, saveDir, torrentSettings).ConfigureAwait(false);
        }

        if (manager.Files.Count > 0)
        {
            if (request.FilePriorities is { Count: > 0 })
            {
                for (var i = 0; i < manager.Files.Count; i++)
                {
                    var prio = request.FilePriorities.TryGetValue(i, out var p)
                        ? MapToMonoPriority(p)
                        : Priority.DoNotDownload;
                    await manager.SetFilePriorityAsync(manager.Files[i], prio).ConfigureAwait(false);
                }
            }
            else if (request.SelectedFileIndices is not null)
            {
                var selected = request.SelectedFileIndices.ToHashSet();
                for (var i = 0; i < manager.Files.Count; i++)
                {
                    var priority = selected.Contains(i) ? Priority.Normal : Priority.DoNotDownload;
                    await manager.SetFilePriorityAsync(manager.Files[i], priority).ConfigureAwait(false);
                }
            }
        }

        var session = new ManagedTorrentSession(item, manager, request.ShareRatioLimit);
        _sessions[item.Id] = session;

        await manager.StartAsync().ConfigureAwait(false);
        EnsureMonitorRunning();

        return item;
    }

    public async Task PauseTorrentAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        if (_sessions.TryGetValue(downloadId, out var session))
        {
            await session.Manager.PauseAsync().ConfigureAwait(false);
            session.Item.Status = DownloadStatus.Paused;
            session.Item.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(session.Item, ct).ConfigureAwait(false);
            return;
        }

        var persisted = await _downloadRepository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
        if (persisted is not null &&
            persisted.Protocol == DownloadProtocol.Torrent &&
            persisted.Status is DownloadStatus.Downloading or DownloadStatus.Seeding or DownloadStatus.Queued)
        {
            persisted.Status = DownloadStatus.Paused;
            persisted.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(persisted, ct).ConfigureAwait(false);
        }
    }

    public async Task ResumeTorrentAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (!_sessions.TryGetValue(downloadId, out var session))
        {
            session = await RehydrateSessionFromRepositoryAsync(downloadId, ct).ConfigureAwait(false);
            if (session is null)
            {
                return;
            }
        }

        await session.Manager.StartAsync().ConfigureAwait(false);
        EnsureMonitorRunning();

        session.Item.Status = DownloadStatus.Downloading;
        session.Item.ErrorMessage = null;
        session.Item.UpdatedAt = DateTimeOffset.UtcNow;
        await _downloadRepository.UpsertAsync(session.Item, ct).ConfigureAwait(false);
    }

    public async Task StopAndRemoveTorrentAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        if (_sessions.TryRemove(downloadId, out var session))
        {
            await session.Manager.StopAsync().ConfigureAwait(false);
            if (_clientEngine is not null)
            {
                var mode = deleteFiles ? RemoveMode.CacheDataAndDownloadedData : RemoveMode.CacheDataOnly;
                await _clientEngine.RemoveAsync(session.Manager, mode).ConfigureAwait(false);
            }

            session.Item.Status = DownloadStatus.Canceled;
            session.Item.UpdatedAt = DateTimeOffset.UtcNow;
            await _downloadRepository.UpsertAsync(session.Item, ct).ConfigureAwait(false);
        }
        else
        {
            var persisted = await _downloadRepository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
            if (persisted is not null && persisted.Protocol == DownloadProtocol.Torrent)
            {
                persisted.Status = DownloadStatus.Canceled;
                persisted.UpdatedAt = DateTimeOffset.UtcNow;
                await _downloadRepository.UpsertAsync(persisted, ct).ConfigureAwait(false);

                if (deleteFiles && !string.IsNullOrWhiteSpace(persisted.FinalPath))
                {
                    TryDeleteTorrentPathSafely(persisted.SaveDirectory, persisted.FinalPath);
                }
            }
        }

        await StopMonitorIfIdleAsync().ConfigureAwait(false);
    }

    private async Task<ManagedTorrentSession?> RehydrateSessionFromRepositoryAsync(string downloadId, CancellationToken ct)
    {
        var item = await _downloadRepository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
        if (item is null ||
            item.Protocol != DownloadProtocol.Torrent ||
            item.Status is DownloadStatus.Completed or DownloadStatus.Canceled)
        {
            return null;
        }

        var saveDir = Path.GetFullPath(string.IsNullOrWhiteSpace(item.SaveDirectory)
            ? AppPaths.GetBaseDirectory()
            : item.SaveDirectory);
        Directory.CreateDirectory(saveDir);

        var engine = await EnsureEngineAsync(ct).ConfigureAwait(false);
        var torrentSettings = new TorrentSettingsBuilder
        {
            MaximumUploadRate = (int)Math.Clamp(item.UploadLimitBps, 0, int.MaxValue),
            AllowDht = true,
            AllowPeerExchange = true
        }.ToSettings();

        TorrentManager? manager = null;
        if (!string.IsNullOrWhiteSpace(item.TorrentInfoHash))
        {
            manager = engine.Torrents.FirstOrDefault(t =>
                string.Equals(t.InfoHashes.V1OrV2.ToHex(), item.TorrentInfoHash, StringComparison.OrdinalIgnoreCase));
        }

        if (manager is null)
        {
            var source = item.Url?.Trim() ?? string.Empty;
            if (source.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) &&
                MagnetLink.TryParse(source, out var magnet) &&
                magnet is not null)
            {
                manager = await engine.AddAsync(magnet, saveDir, torrentSettings).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(source) && File.Exists(source))
            {
                var torrent = await MonoTorrent.Torrent.LoadAsync(source).ConfigureAwait(false);
                manager = await engine.AddAsync(torrent, saveDir, torrentSettings).ConfigureAwait(false);
            }
            else if (!string.IsNullOrWhiteSpace(item.TorrentInfoHash))
            {
                var fallbackMagnetUri = $"magnet:?xt=urn:btih:{item.TorrentInfoHash}&dn={Uri.EscapeDataString(item.Filename)}";
                if (MagnetLink.TryParse(fallbackMagnetUri, out var fallbackMagnet) && fallbackMagnet is not null)
                {
                    manager = await engine.AddAsync(fallbackMagnet, saveDir, torrentSettings).ConfigureAwait(false);
                }
            }
        }

        if (manager is null)
        {
            _logger.LogWarning("Unable to rehydrate torrent {DownloadId}: source '{Source}' is unavailable.", downloadId, item.Url);
            return null;
        }

        if (!string.IsNullOrWhiteSpace(item.TorrentSelectedFilesJson) && manager.Files.Count > 0)
        {
            try
            {
                var selectedIndices = JsonSerializer.Deserialize<int[]>(item.TorrentSelectedFilesJson);
                if (selectedIndices is not null)
                {
                    var selectedSet = selectedIndices.ToHashSet();
                    for (var i = 0; i < manager.Files.Count; i++)
                    {
                        var priority = selectedSet.Contains(i) ? Priority.Normal : Priority.DoNotDownload;
                        await manager.SetFilePriorityAsync(manager.Files[i], priority).ConfigureAwait(false);
                    }
                }
            }
            catch (JsonException ex)
            {
                _logger.LogWarning(ex, "Ignoring malformed TorrentSelectedFilesJson for {DownloadId}.", downloadId);
            }
        }

        var session = new ManagedTorrentSession(item, manager, item.ShareRatioLimit);
        return _sessions.GetOrAdd(item.Id, session);
    }

    private static void TryDeleteTorrentPathSafely(string saveDirectory, string targetPath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(saveDirectory) || string.IsNullOrWhiteSpace(targetPath))
            {
                return;
            }

            var fullRoot = Path.GetFullPath(saveDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullTarget = Path.GetFullPath(targetPath);
            var rootPrefix = fullRoot + Path.DirectorySeparatorChar;
            if (!fullTarget.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            if (File.Exists(fullTarget))
            {
                File.Delete(fullTarget);
            }
            else if (Directory.Exists(fullTarget))
            {
                Directory.Delete(fullTarget, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    public IReadOnlyList<TorrentProgressSnapshot> GetActiveTorrents() =>
        _sessions.Values.Select(static s => s.BuildSnapshot()).ToList();

    private async Task<ClientEngine> EnsureEngineAsync(CancellationToken ct)
    {
        if (_clientEngine is not null && !_clientEngine.Disposed)
        {
            return _clientEngine;
        }

        await _engineLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_clientEngine is not null && !_clientEngine.Disposed)
            {
                return _clientEngine;
            }

            var cacheDir = Path.Combine(AppPaths.GetBaseDirectory(), "torrent-cache");
            Directory.CreateDirectory(cacheDir);

            var settings = new EngineSettingsBuilder
            {
                CacheDirectory = cacheDir,
                AllowPortForwarding = false,
                AllowLocalPeerDiscovery = true,
                AutoSaveLoadDhtCache = true,
                AutoSaveLoadFastResume = true,
                AutoSaveLoadMagnetLinkMetadata = true,
                ListenEndPoints = new Dictionary<string, IPEndPoint>
                {
                    ["ipv4"] = new IPEndPoint(IPAddress.Any, 0)
                }
            }.ToSettings();

            _clientEngine = new ClientEngine(settings);
            return _clientEngine;
        }
        finally
        {
            _engineLock.Release();
        }
    }

    private void EnsureMonitorRunning()
    {
        lock (_monitorLock)
        {
            if (_monitorTask is not null && !_monitorTask.IsCompleted)
            {
                return;
            }

            _monitorCts?.Dispose();
            _monitorCts = new CancellationTokenSource();
            var ct = _monitorCts.Token;
            _monitorTask = Task.Run(() => MonitorLoopAsync(ct), CancellationToken.None);
        }
    }

    private async Task StopMonitorIfIdleAsync()
    {
        CancellationTokenSource? toCancel = null;
        lock (_monitorLock)
        {
            if (!_sessions.IsEmpty || _monitorCts is null)
            {
                return;
            }

            toCancel = _monitorCts;
        }

        if (toCancel is not null)
        {
            await toCancel.CancelAsync().ConfigureAwait(false);
        }
    }

    private async Task MonitorLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_sessions.IsEmpty)
                {
                    break;
                }

                foreach (var session in _sessions.Values)
                {
                    var snapshot = session.BuildSnapshot();
                    session.Item.DownloadedBytes = snapshot.DownloadedBytes;
                    session.Item.TotalBytes = snapshot.TotalBytes;
                    session.Item.Status = snapshot.Status;

                    if (session.Manager.State == TorrentState.Seeding &&
                        ShouldStopSeeding(snapshot.DownloadedBytes, snapshot.UploadedBytes, session.ShareRatioLimit))
                    {
                        await session.Manager.StopAsync().ConfigureAwait(false);
                        session.Item.Status = DownloadStatus.Completed;
                        session.Item.CompletedAt = DateTimeOffset.UtcNow;
                        _sessions.TryRemove(session.Item.Id, out _);
                        await _downloadRepository.UpsertAsync(session.Item, ct).ConfigureAwait(false);
                        snapshot = snapshot with { Status = DownloadStatus.Completed };
                    }
                    else
                    {
                        await _downloadRepository.UpdateProgressAsync(session.Item.Id, snapshot.DownloadedBytes, snapshot.Status, ct)
                            .ConfigureAwait(false);
                    }

                    TorrentProgressUpdated?.Invoke(this, snapshot);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Expected on idle/shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Torrent monitor loop stopped unexpectedly.");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_monitorCts is not null)
        {
            await _monitorCts.CancelAsync().ConfigureAwait(false);
            if (_monitorTask is not null)
            {
                try
                {
                    await _monitorTask.ConfigureAwait(false);
                }
                catch
                {
                    // Best effort on dispose.
                }
            }

            _monitorCts.Dispose();
        }

        if (_clientEngine is not null)
        {
            await _clientEngine.StopAllAsync().ConfigureAwait(false);
            _clientEngine.Dispose();
            _clientEngine = null;
        }

        _engineLock.Dispose();
    }

    private sealed class ManagedTorrentSession
    {
        public ManagedTorrentSession(DownloadItem item, TorrentManager manager, double? shareRatioLimit)
        {
            Item = item;
            Manager = manager;
            ShareRatioLimit = shareRatioLimit;
        }

        public DownloadItem Item { get; }
        public TorrentManager Manager { get; }
        public double? ShareRatioLimit { get; }

        public TorrentProgressSnapshot BuildSnapshot()
        {
            var downloaded = Manager.Monitor.DataBytesReceived;
            var uploaded = Manager.Monitor.DataBytesSent;
            var total = Manager.Torrent?.Size ?? Item.TotalBytes;
            var status = Manager.State switch
            {
                TorrentState.Seeding => DownloadStatus.Seeding,
                TorrentState.Paused => DownloadStatus.Paused,
                TorrentState.Stopped => DownloadStatus.Completed,
                TorrentState.Error => DownloadStatus.Failed,
                _ => DownloadStatus.Downloading
            };

            return new TorrentProgressSnapshot(
                DownloadId: Item.Id,
                Name: Manager.Torrent?.Name ?? Item.Filename,
                InfoHash: Item.TorrentInfoHash ?? string.Empty,
                Status: status,
                ProgressPercent: Manager.Progress,
                TotalBytes: total,
                DownloadedBytes: downloaded,
                UploadedBytes: uploaded,
                DownloadRateBps: Manager.Monitor.DownloadRate,
                UploadRateBps: Manager.Monitor.UploadRate,
                Seeders: Manager.Peers.Seeds,
                Peers: Manager.Peers.Leechs,
                ShareRatio: ComputeShareRatio(downloaded, uploaded),
                ShareRatioLimit: ShareRatioLimit);
        }
    }
}
