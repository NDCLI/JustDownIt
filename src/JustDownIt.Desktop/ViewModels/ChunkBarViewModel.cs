using CommunityToolkit.Mvvm.ComponentModel;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class ChunkBarViewModel : ObservableObject
{
    [ObservableProperty]
    private int _chunkIndex;

    [ObservableProperty]
    private long _startOffset;

    [ObservableProperty]
    private long _endOffset;

    [ObservableProperty]
    private long _currentOffset;

    [ObservableProperty]
    private ChunkState _state;

    public double ProgressRatio
    {
        get
        {
            if (EndOffset < StartOffset)
            {
                return State == ChunkState.Completed ? 1.0 : 0.0;
            }

            var length = (double)(EndOffset - StartOffset + 1);
            var done = Math.Clamp(CurrentOffset - StartOffset, 0, length);
            return done / length;
        }
    }

    public string ChunkLabel => $"#{ChunkIndex + 1}";

    public string PercentDisplay => $"{ProgressRatio * 100.0:0}%";

    public void UpdateFrom(ChunkSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ChunkIndex = snapshot.ChunkIndex;
        StartOffset = snapshot.StartOffset;
        EndOffset = snapshot.EndOffset;
        CurrentOffset = snapshot.CurrentOffset;
        State = snapshot.State;
        OnPropertyChanged(nameof(ProgressRatio));
        OnPropertyChanged(nameof(ChunkLabel));
        OnPropertyChanged(nameof(PercentDisplay));
    }

    public void UpdateFrom(DownloadChunk chunk)
    {
        ArgumentNullException.ThrowIfNull(chunk);
        ChunkIndex = chunk.ChunkIndex;
        StartOffset = chunk.StartOffset;
        EndOffset = chunk.EndOffset;
        CurrentOffset = chunk.CurrentOffset;
        State = chunk.State;
        OnPropertyChanged(nameof(ProgressRatio));
        OnPropertyChanged(nameof(ChunkLabel));
        OnPropertyChanged(nameof(PercentDisplay));
    }
}
