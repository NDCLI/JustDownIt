using JustDownIt.Core.Models;

namespace JustDownIt.Core.Abstractions;

public interface ITorrentEngine : IAsyncDisposable
{
    event EventHandler<TorrentProgressSnapshot>? TorrentProgressUpdated;
    bool IsEngineRunning { get; }
    Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
    Task<TorrentMetadata> InspectAsync(string sourcePathOrMagnet, CancellationToken ct = default);
    Task<TorrentMetadata> InspectMagnetMetadataAsync(
        string magnetUri,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default) => InspectAsync(magnetUri, ct);
    Task<IReadOnlyList<TorrentFileEntry>> GetTorrentFilesAsync(string downloadId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<TorrentFileEntry>>([]);
    Task UpdateTorrentFileSelectionAsync(
        string downloadId,
        IReadOnlyDictionary<int, TorrentFilePriority> filePriorities,
        CancellationToken ct = default) => Task.CompletedTask;
    Task<DownloadItem> StartTorrentAsync(TorrentStartRequest request, CancellationToken ct = default);
    Task PauseTorrentAsync(string downloadId, CancellationToken ct = default);
    Task ResumeTorrentAsync(string downloadId, CancellationToken ct = default);
    Task StopAndRemoveTorrentAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default);
    IReadOnlyList<TorrentProgressSnapshot> GetActiveTorrents();
}

public interface IRemoteWebHostService : IAsyncDisposable
{
    bool IsRunning { get; }
    string? ListeningUrl { get; }
    string GenerateApiKey();
    Task StartAsync(string bindAddress, int port, string apiKey, CancellationToken ct = default);
    Task StopAsync(CancellationToken ct = default);
}
