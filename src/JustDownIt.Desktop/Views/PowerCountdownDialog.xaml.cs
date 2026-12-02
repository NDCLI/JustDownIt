using System.Windows.Threading;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class PowerCountdownDialog : AppFluentWindow
{
    private readonly PowerCountdownViewModel _viewModel;
    private readonly DispatcherTimer _timer;

    public PowerCountdownDialog(
        PowerCountdownViewModel viewModel,
        PostCompletionAction action,
        ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _viewModel.Initialize(action);
        DataContext = _viewModel;

        _timer = new DispatcherTimer(DispatcherPriority.Normal, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += async (_, _) => await _viewModel.TickAsync();

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => themeManager.ApplyToWindow(this);
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _viewModel.CloseRequested -= OnCloseRequested;
            _timer.Stop();
        };
    }

    private void OnCloseRequested(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            Close();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(Close);
        }
    }
}
