using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class TaskDetailsWindow : FluentWindow
{
    private readonly TaskDetailsViewModel _viewModel;
    private readonly string _downloadId;
    private readonly ThemeManagerService _themeManager;

    public TaskDetailsWindow(
        TaskDetailsViewModel viewModel,
        string downloadId,
        ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _downloadId = downloadId;
        _themeManager = themeManager;
        DataContext = _viewModel;

        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, _themeManager.IsDarkTheme);
        Loaded += async (_, _) => await _viewModel.LoadAsync(_downloadId);
    }
}
