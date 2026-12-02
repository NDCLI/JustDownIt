using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class MediaDownloadDialog : AppFluentWindow
{
    private readonly MediaDownloadViewModel _viewModel;

    public MediaDownloadDialog(MediaDownloadViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => themeManager.ApplyToWindow(this);
        Closed += (_, _) => _viewModel.CloseRequested -= OnCloseRequested;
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
