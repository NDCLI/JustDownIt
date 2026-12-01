using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop.Views;

public partial class CategoryRulesWindow : FluentWindow
{
    private readonly CategoryRulesViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;

    public CategoryRulesWindow(CategoryRulesViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, _themeManager.IsDarkTheme);
        Loaded += async (_, _) => await _viewModel.LoadAsync();
        _viewModel.CloseRequested += (_, _) => Close();
    }
}
