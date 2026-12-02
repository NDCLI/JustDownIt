using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class RefreshAddressDialog : AppFluentWindow
{
    private readonly RefreshAddressViewModel _viewModel;
    private readonly string _downloadId;
    private readonly ThemeManagerService _themeManager;

    public RefreshAddressDialog(
        RefreshAddressViewModel viewModel,
        string downloadId,
        ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _downloadId = downloadId;
        _themeManager = themeManager;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += async (_, _) => await _viewModel.LoadAsync(_downloadId);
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
