using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class TaskDetailsViewModel : ObservableObject
{
    private readonly IDownloadEngine _engine;
    private readonly IDownloadRepository _repository;

    [ObservableProperty]
    private string _downloadId = string.Empty;

    [ObservableProperty]
    private string _filename = string.Empty;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _finalPath = string.Empty;

    [ObservableProperty]
    private DownloadStatus _status;

    [ObservableProperty]
    private string _sizeDisplay = "—";

    [ObservableProperty]
    private string _hashDisplay = "Not verified";

    [ObservableProperty]
    private string _refreshedUrlInput = string.Empty;

    [ObservableProperty]
    private string? _statusFeedback;

    public TaskDetailsViewModel(IDownloadEngine engine, IDownloadRepository repository)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
    }

    public ObservableCollection<ChunkBarViewModel> Chunks { get; } = [];
    public ObservableCollection<DownloadLogEntry> Logs { get; } = [];

    public async Task LoadAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        DownloadId = downloadId;

        var item = await _repository.GetByIdAsync(downloadId, ct).ConfigureAwait(false);
        if (item is null)
        {
            return;
        }

        Filename = item.Filename;
        Url = item.Url;
        RefreshedUrlInput = item.Url;
        FinalPath = item.FinalPath;
        Status = item.Status;
        SizeDisplay = item.TotalBytes > 0
            ? $"{DownloadRowViewModel.FormatBytes(item.DownloadedBytes)} / {DownloadRowViewModel.FormatBytes(item.TotalBytes)}"
            : DownloadRowViewModel.FormatBytes(item.DownloadedBytes);

        HashDisplay = item.HashVerified switch
        {
            true => $"Verified ({item.ExpectedHashAlgo}): {item.ActualHashValue}",
            false => $"Mismatch ({item.ExpectedHashAlgo}): {item.ActualHashValue}",
            _ => "None"
        };

        var chunks = await _repository.GetChunksAsync(downloadId, ct).ConfigureAwait(false);
        Chunks.Clear();
        foreach (var c in chunks)
        {
            var bar = new ChunkBarViewModel();
            bar.UpdateFrom(new ChunkSnapshot(c.ChunkIndex, c.StartOffset, c.EndOffset, c.CurrentOffset, c.State));
            Chunks.Add(bar);
        }

        var logs = await _repository.GetLogsAsync(downloadId, 200, ct).ConfigureAwait(false);
        Logs.Clear();
        foreach (var log in logs)
        {
            Logs.Add(log);
        }
    }

    [RelayCommand]
    private async Task RefreshLinkAsync()
    {
        if (string.IsNullOrWhiteSpace(DownloadId) || string.IsNullOrWhiteSpace(RefreshedUrlInput))
        {
            return;
        }

        await _engine.RefreshDownloadUrlAsync(DownloadId, RefreshedUrlInput.Trim()).ConfigureAwait(false);
        StatusFeedback = "Download URL refreshed and resumed.";
        await LoadAsync(DownloadId).ConfigureAwait(false);
    }
}
