using System.Windows;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class BatchDownloadDialog : FluentWindow
{
    private readonly BatchDownloadViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;

    public BatchDownloadDialog(BatchDownloadViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, _themeManager.IsDarkTheme);
        Closed += (_, _) => _viewModel.CloseRequested -= OnCloseRequested;
    }

    private void OnImportTxtClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Text files (*.txt)|*.txt|All files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            _ = _viewModel.ImportFileCommand.ExecuteAsync(dialog.FileName);
        }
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
