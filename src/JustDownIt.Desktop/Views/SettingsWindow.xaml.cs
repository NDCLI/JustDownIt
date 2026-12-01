using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class SettingsWindow : AppFluentWindow
{
    private readonly SettingsViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;
    private bool _saved;

    public SettingsWindow(SettingsViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += (_, _) => _ = _viewModel.CheckMediaToolsCommand.ExecuteAsync(null);
        Closed += (_, _) =>
        {
            _viewModel.CloseRequested -= OnCloseRequested;
            if (!_saved)
            {
                _viewModel.RevertPreview();
            }

            _viewModel.Dispose();
        };
    }

    private void OnCloseRequested(object? sender, bool saved)
    {
        Dispatcher.Invoke(() =>
        {
            _saved = saved;
            DialogResult = saved;
            Close();
        });
    }
}
