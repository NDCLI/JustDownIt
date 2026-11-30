using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class SettingsWindow : FluentWindow
{
    private readonly SettingsViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;

    public SettingsWindow(SettingsViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, _themeManager.IsDarkTheme);
        Closed += (_, _) => _viewModel.CloseRequested -= OnCloseRequested;
    }

    private void OnCloseRequested(object? sender, bool saved)
    {
        Dispatcher.Invoke(() =>
        {
            DialogResult = saved;
            Close();
        });
    }
}
