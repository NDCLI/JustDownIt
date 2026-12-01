using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class TaskDetailsWindow : AppFluentWindow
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

        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += async (_, _) => await _viewModel.LoadAsync(_downloadId);
    }
}
