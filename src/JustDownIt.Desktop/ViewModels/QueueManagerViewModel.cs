using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class QueueManagerViewModel : ObservableObject
{
    private readonly IQueueManager _queueManager;

    [ObservableProperty]
    private DownloadQueue? _selectedQueue;

    [ObservableProperty]
    private string _editName = string.Empty;

    [ObservableProperty]
    private int _editMaxConcurrent = 4;

    [ObservableProperty]
    private bool _editScheduleEnabled;

    [ObservableProperty]
    private string _editStartTime = "00:00";

    [ObservableProperty]
    private string _editStopTime = "06:00";

    [ObservableProperty]
    private PostCompletionAction _editPostAction = PostCompletionAction.None;

    [ObservableProperty]
    private string? _statusMessage;

    public QueueManagerViewModel(IQueueManager queueManager)
    {
        _queueManager = queueManager ?? throw new ArgumentNullException(nameof(queueManager));
    }

    public ObservableCollection<DownloadQueue> Queues { get; } = [];
    public IReadOnlyList<PostCompletionAction> PostActions { get; } = Enum.GetValues<PostCompletionAction>();

    public async Task LoadAsync(CancellationToken ct = default)
    {
        var all = await _queueManager.GetQueuesAsync(ct).ConfigureAwait(false);
        Queues.Clear();
        foreach (var q in all)
        {
            Queues.Add(q);
        }

        if (SelectedQueue is null && Queues.Count > 0)
        {
            SelectedQueue = Queues[0];
        }
    }

    partial void OnSelectedQueueChanged(DownloadQueue? value)
    {
        if (value is null)
        {
            return;
        }

        EditName = value.Name;
        EditMaxConcurrent = value.MaxConcurrent;
        EditScheduleEnabled = value.ScheduleEnabled;
        EditStartTime = value.StartTime ?? "00:00";
        EditStopTime = value.StopTime ?? "06:00";
        EditPostAction = value.PostAction;
    }

    [RelayCommand]
    private async Task SaveSelectedAsync()
    {
        if (SelectedQueue is null || string.IsNullOrWhiteSpace(EditName))
        {
            return;
        }

        SelectedQueue.Name = EditName.Trim();
        SelectedQueue.MaxConcurrent = Math.Clamp(EditMaxConcurrent, 1, 16);
        SelectedQueue.ScheduleEnabled = EditScheduleEnabled;
        SelectedQueue.StartTime = EditScheduleEnabled ? EditStartTime?.Trim() : null;
        SelectedQueue.StopTime = EditScheduleEnabled ? EditStopTime?.Trim() : null;
        SelectedQueue.PostAction = EditPostAction;

        await _queueManager.SaveQueueAsync(SelectedQueue).ConfigureAwait(false);
        StatusMessage = $"Saved '{SelectedQueue.Name}'.";
        await LoadAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task AddQueueAsync()
    {
        var id = "q_" + Guid.NewGuid().ToString("N")[..8];
        var created = new DownloadQueue
        {
            Id = id,
            Name = $"Queue {Queues.Count + 1}",
            MaxConcurrent = 3,
            DaysMask = 127,
            CreatedAt = DateTimeOffset.UtcNow
        };

        await _queueManager.SaveQueueAsync(created).ConfigureAwait(false);
        await LoadAsync().ConfigureAwait(false);
        SelectedQueue = Queues.FirstOrDefault(q => q.Id == id);
    }

    [RelayCommand]
    private async Task DeleteSelectedAsync()
    {
        if (SelectedQueue is null || SelectedQueue.IsDefault)
        {
            StatusMessage = "Default queue cannot be deleted.";
            return;
        }

        var id = SelectedQueue.Id;
        await _queueManager.DeleteQueueAsync(id).ConfigureAwait(false);
        SelectedQueue = null;
        await LoadAsync().ConfigureAwait(false);
    }
}
