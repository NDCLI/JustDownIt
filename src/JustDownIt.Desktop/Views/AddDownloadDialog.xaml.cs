using System.Windows;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class AddDownloadDialog : FluentWindow
{
    private readonly AddDownloadViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;

    public AddDownloadDialog(AddDownloadViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, _themeManager.IsDarkTheme);
        Closed += (_, _) => _viewModel.CloseRequested -= OnCloseRequested;
    }

    private void OnCloseRequested(object? sender, bool accepted)
    {
        Dispatcher.Invoke(() =>
        {
            DialogResult = accepted;
            Close();
        });
    }
}
