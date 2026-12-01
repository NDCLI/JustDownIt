using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class MiniWidgetViewModel : ObservableObject
{
    private readonly IDownloadEngine _engine;
    private readonly IWindowNavigator _navigator;

    [ObservableProperty]
    private string _aggregateSpeedDisplay = "0 B/s";

    [ObservableProperty]
    private int _activeCount;

    [ObservableProperty]
    private double _aggregateProgressPercent;

    [ObservableProperty]
    private string _powerModeLabel = "AC";

    [ObservableProperty]
    private bool _isFlyoutOpen;

    public MiniWidgetViewModel(IDownloadEngine engine, IWindowNavigator navigator)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
    }

    public ObservableCollection<DownloadRowViewModel> ActiveTasks { get; } = [];

    public void UpdateFromSnapshot(EngineSnapshot snapshot, PowerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        ActiveCount = snapshot.ActiveDownloadCount;
        AggregateSpeedDisplay = snapshot.AggregateSpeedBytesPerSecond > 0
            ? DownloadRowViewModel.FormatSpeed(snapshot.AggregateSpeedBytesPerSecond)
            : "Idle";

        PowerModeLabel = profile switch
        {
            PowerProfile.BatterySaver => "ECO+",
            PowerProfile.Battery => "BAT",
            _ => "AC"
        };

        long totalBytes = 0;
        long downloadedBytes = 0;
        foreach (var item in snapshot.Items)
        {
            if (item.TotalBytes > 0)
            {
                totalBytes += item.TotalBytes;
                downloadedBytes += Math.Min(item.DownloadedBytes, item.TotalBytes);
            }
        }

        AggregateProgressPercent = totalBytes > 0
            ? Math.Clamp((downloadedBytes * 100.0) / totalBytes, 0.0, 100.0)
            : 0.0;

        var activeIds = snapshot.Items.Select(static i => i.DownloadId).ToHashSet(StringComparer.Ordinal);
        for (var i = ActiveTasks.Count - 1; i >= 0; i--)
        {
            if (!activeIds.Contains(ActiveTasks[i].Id))
            {
                ActiveTasks.RemoveAt(i);
            }
        }

        foreach (var snap in snapshot.Items)
        {
            var existing = ActiveTasks.FirstOrDefault(r => string.Equals(r.Id, snap.DownloadId, StringComparison.Ordinal));
            if (existing is null)
            {
                var row = new DownloadRowViewModel(new DownloadItem
                {
                    Id = snap.DownloadId,
                    Filename = snap.Filename,
                    Status = snap.Status,
                    TotalBytes = snap.TotalBytes,
                    DownloadedBytes = snap.DownloadedBytes,
                    ErrorMessage = snap.ErrorMessage
                });
                row.ApplySnapshot(snap);
                ActiveTasks.Add(row);
            }
            else
            {
                existing.ApplySnapshot(snap);
            }
        }
    }

    [RelayCommand]
    private void ToggleFlyout()
    {
        IsFlyoutOpen = !IsFlyoutOpen;
    }

    [RelayCommand]
    private async Task PauseOrResumeTaskAsync(DownloadRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
        {
            await _engine.PauseAsync(row.Id).ConfigureAwait(false);
        }
        else
        {
            await _engine.ResumeAsync(row.Id).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenMainWindow()
    {
        IsFlyoutOpen = false;
        _navigator.ShowMainWindow();
    }

    [RelayCommand]
    private void HideToTray()
    {
        IsFlyoutOpen = false;
        _navigator.SetMiniWidgetVisible(false);
    }

    [RelayCommand]
    private void ExitApplication()
    {
        IsFlyoutOpen = false;
        _navigator.RequestExitApplication();
    }
}
