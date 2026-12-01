using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class TorrentFileOptionViewModel : ObservableObject
{
    public TorrentFileOptionViewModel(TorrentFileEntry entry)
    {
        Index = entry.Index;
        RelativePath = entry.RelativePath;
        LengthBytes = entry.LengthBytes;
        _isSelected = entry.Selected;
    }

    public int Index { get; }
    public string RelativePath { get; }
    public long LengthBytes { get; }
    public string SizeDisplay => DownloadRowViewModel.FormatBytes(LengthBytes);

    [ObservableProperty]
    private bool _isSelected;
}

public sealed partial class TorrentSelectionViewModel : ObservableObject
{
    private readonly ITorrentEngine _torrentEngine;
    private readonly PortableSettings _settings;

    [ObservableProperty]
    private string _sourceInput = string.Empty;

    [ObservableProperty]
    private string _saveDirectory = string.Empty;

    [ObservableProperty]
    private string _torrentName = string.Empty;

    [ObservableProperty]
    private string _infoHash = string.Empty;

    [ObservableProperty]
    private long _uploadLimitKbps;

    [ObservableProperty]
    private double _shareRatioLimit = 1.0;

    [ObservableProperty]
    private string? _statusMessage;

    public TorrentSelectionViewModel(ITorrentEngine torrentEngine, PortableSettings settings)
    {
        _torrentEngine = torrentEngine ?? throw new ArgumentNullException(nameof(torrentEngine));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _saveDirectory = _settings.DefaultDownloadDirectory;
    }

    public ObservableCollection<TorrentFileOptionViewModel> Files { get; } = [];

    public event EventHandler<bool>? CloseRequested;

    [RelayCommand]
    private async Task InspectAsync()
    {
        if (string.IsNullOrWhiteSpace(SourceInput))
        {
            StatusMessage = "Enter a .torrent path or magnet:? link.";
            return;
        }

        try
        {
            var meta = await _torrentEngine.InspectAsync(SourceInput.Trim()).ConfigureAwait(false);
            TorrentName = meta.Name;
            InfoHash = meta.InfoHash;
            Files.Clear();
            foreach (var f in meta.Files)
            {
                Files.Add(new TorrentFileOptionViewModel(f));
            }

            StatusMessage = meta.IsMagnet
                ? $"Magnet ready ({meta.InfoHash[..8]}...)"
                : $"{Files.Count} file(s) · {DownloadRowViewModel.FormatBytes(meta.TotalBytes)}";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void SelectAll()
    {
        foreach (var f in Files)
        {
            f.IsSelected = true;
        }
    }

    [RelayCommand]
    private void SelectNone()
    {
        foreach (var f in Files)
        {
            f.IsSelected = false;
        }
    }

    [RelayCommand]
    private async Task StartAsync()
    {
        if (string.IsNullOrWhiteSpace(SourceInput))
        {
            StatusMessage = "Specify a .torrent file or magnet link.";
            return;
        }

        try
        {
            IReadOnlyList<int>? selectedIndices = Files.Count > 0
                ? Files.Where(static f => f.IsSelected).Select(static f => f.Index).ToList()
                : null;

            await _torrentEngine.StartTorrentAsync(new TorrentStartRequest(
                SourcePathOrMagnet: SourceInput.Trim(),
                SaveDirectory: string.IsNullOrWhiteSpace(SaveDirectory) ? _settings.DefaultDownloadDirectory : SaveDirectory.Trim(),
                SelectedFileIndices: selectedIndices,
                UploadLimitBytesPerSecond: Math.Max(0, UploadLimitKbps) * 1024L,
                ShareRatioLimit: ShareRatioLimit > 0 ? ShareRatioLimit : null)).ConfigureAwait(false);

            CloseRequested?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
