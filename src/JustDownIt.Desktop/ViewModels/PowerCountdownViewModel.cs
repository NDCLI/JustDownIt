using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class PowerCountdownViewModel : ObservableObject
{
    private readonly ISystemPowerActionExecutor _executor;
    private bool _completedOrCanceled;

    [ObservableProperty]
    private PostCompletionAction _action;

    [ObservableProperty]
    private int _secondsRemaining = 30;

    [ObservableProperty]
    private string _promptText = string.Empty;

    public PowerCountdownViewModel(ISystemPowerActionExecutor executor)
    {
        _executor = executor ?? throw new ArgumentNullException(nameof(executor));
    }

    public bool WasCanceled { get; private set; }
    public bool WasExecuted { get; private set; }

    public event EventHandler? CloseRequested;

    public void Initialize(PostCompletionAction action, int initialSeconds = 30)
    {
        Action = action;
        SecondsRemaining = Math.Max(1, initialSeconds);
        _completedOrCanceled = false;
        WasCanceled = false;
        WasExecuted = false;
        UpdatePrompt();
    }

    public async Task TickAsync()
    {
        if (_completedOrCanceled)
        {
            return;
        }

        if (SecondsRemaining > 1)
        {
            SecondsRemaining--;
            UpdatePrompt();
            return;
        }

        SecondsRemaining = 0;
        await ExecuteNowAsync().ConfigureAwait(false);
    }

    [RelayCommand]
    private async Task ExecuteNowAsync()
    {
        if (_completedOrCanceled)
        {
            return;
        }

        _completedOrCanceled = true;
        WasExecuted = true;
        await _executor.ExecuteAsync(Action).ConfigureAwait(false);
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel()
    {
        if (_completedOrCanceled)
        {
            return;
        }

        _completedOrCanceled = true;
        WasCanceled = true;
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void UpdatePrompt()
    {
        PromptText = $"Queue finished. System will {Action} in {SecondsRemaining} second(s)...";
    }
}
