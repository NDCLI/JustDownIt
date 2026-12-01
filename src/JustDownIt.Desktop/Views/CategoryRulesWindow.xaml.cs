using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class CategoryRulesWindow : AppFluentWindow
{
    private readonly CategoryRulesViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;

    public CategoryRulesWindow(CategoryRulesViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += async (_, _) => await _viewModel.LoadAsync();
        _viewModel.CloseRequested += (_, _) => Close();
    }
}
