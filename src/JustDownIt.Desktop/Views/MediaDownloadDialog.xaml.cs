using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class MediaDownloadDialog : FluentWindow
{
    private readonly MediaDownloadViewModel _viewModel;

    public MediaDownloadDialog(MediaDownloadViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, themeManager.IsDarkTheme);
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
