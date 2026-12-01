using System.Windows;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class TorrentSelectionDialog : FluentWindow
{
    private readonly TorrentSelectionViewModel _viewModel;

    public TorrentSelectionDialog(TorrentSelectionViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, themeManager.IsDarkTheme);
        Closed += (_, _) => _viewModel.CloseRequested -= OnCloseRequested;
    }

    private void OnBrowseClicked(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Torrent files (*.torrent)|*.torrent|All files (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) == true)
        {
            _viewModel.SourceInput = dialog.FileName;
            _ = _viewModel.InspectCommand.ExecuteAsync(null);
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
