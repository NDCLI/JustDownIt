using System.Windows.Threading;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class PowerCountdownDialog : FluentWindow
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

        _viewModel.CloseRequested += (_, _) => Dispatcher.Invoke(Close);
        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, themeManager.IsDarkTheme);
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) => _timer.Stop();
    }
}
