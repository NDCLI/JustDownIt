using System.ComponentModel;
using System.Windows;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Wpf.Ui.Controls;

namespace JustDownIt.Desktop;

public partial class MainWindow : FluentWindow
{
    private readonly MainViewModel _viewModel;
    private readonly PortableSettings _settings;
    private readonly ThemeManagerService _themeManager;
    private bool _allowExit;

    public MainWindow(
        MainViewModel viewModel,
        PortableSettings settings,
        ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _settings = settings;
        _themeManager = themeManager;
        DataContext = _viewModel;

        SourceInitialized += (_, _) => Win32WindowHelper.ApplyAdaptiveChrome(this, _themeManager.IsDarkTheme, _themeManager.CurrentBackdrop);
        Loaded += async (_, _) => await _viewModel.LoadAsync();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _viewModel.HandleWindowRestored();
            }
        };
        Closing += OnMainWindowClosing;
    }

    public void ForceCloseForShutdown()
    {
        _allowExit = true;
        Close();
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowExit || !_settings.MinimizeToTrayOnClose)
        {
            return;
        }

        e.Cancel = true;
        Hide();
        _viewModel.HandleWindowHiddenToTray();
    }
}
