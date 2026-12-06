using System.Windows;
using JustDownIt.Core.Engine;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class AddDownloadDialog : AppFluentWindow
{
    private readonly AddDownloadViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;
    private readonly IRemoteZipService? _remoteZipService;

    public AddDownloadDialog(
        AddDownloadViewModel viewModel,
        ThemeManagerService themeManager,
        IRemoteZipService? remoteZipService = null)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        _remoteZipService = remoteZipService;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Closed += (_, _) => _viewModel.CloseRequested -= OnCloseRequested;
    }

    private void OnInspectRemoteZipClicked(object sender, RoutedEventArgs e)
    {
        var zipSvc = _remoteZipService ?? new RemoteZipService();
        var picker = new RemoteZipPickerDialog(
            zipSvc,
            _themeManager,
            _viewModel.Url,
            _viewModel.SaveDirectory,
            _viewModel.GetParsedHeaders(),
            string.IsNullOrWhiteSpace(_viewModel.Cookies) ? null : _viewModel.Cookies.Trim(),
            _viewModel.GetParsedProxy())
        {
            Owner = this
        };
        picker.ShowDialog();
        if (_remoteZipService is null && zipSvc is IDisposable d)
        {
            d.Dispose();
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
