using System.ComponentModel;
using System.Windows;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop;

public partial class MainWindow : AppFluentWindow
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

        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += async (_, _) =>
        {
            _viewModel.AdaptSidebarToViewportHeight(ActualHeight);
            await _viewModel.LoadAsync();
        };
        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged)
            {
                _viewModel.AdaptSidebarToViewportHeight(e.NewSize.Height);
            }
        };
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                _viewModel.HandleWindowHiddenToTray();
            }
            else if (IsVisible)
            {
                _viewModel.HandleWindowRestored();
            }
        };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized)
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
        if (_allowExit)
        {
            return;
        }

        if (!_settings.MinimizeToTrayOnClose)
        {
            if (Application.Current is App app)
            {
                e.Cancel = true;
                app.ShutdownApplication();
            }

            return;
        }

        e.Cancel = true;
        Hide();
        _viewModel.HandleWindowHiddenToTray();
    }
}
