using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class QueueManagerWindow : AppFluentWindow
{
    private readonly QueueManagerViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;

    public QueueManagerWindow(QueueManagerViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += async (_, _) => await _viewModel.LoadAsync();
    }
}
