using System.Windows;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Win32;

namespace JustDownIt.Desktop.Views;

public partial class TorrentSelectionDialog : AppFluentWindow
{
    private readonly TorrentSelectionViewModel _viewModel;

    public TorrentSelectionDialog(TorrentSelectionViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => themeManager.ApplyToWindow(this);
        Closed += (_, _) =>
        {
            _viewModel.CloseRequested -= OnCloseRequested;
            _viewModel.Dispose();
        };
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
        void ApplyClose()
        {
            try
            {
                DialogResult = accepted;
            }
            catch (InvalidOperationException)
            {
                // Window not shown modally or already closing.
            }

            Close();
        }

        if (Dispatcher.CheckAccess())
        {
            ApplyClose();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(ApplyClose);
        }
    }
}
