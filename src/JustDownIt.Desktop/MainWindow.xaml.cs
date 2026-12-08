using System.ComponentModel;
using System.Windows;
using System.Windows.Media.Animation;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop;

public partial class MainWindow : AppFluentWindow
{
    private const double InspectorExpandedHeight = 192.0;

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

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += async (_, _) =>
        {
            ApplyInspectorDrawerState(_viewModel.IsInspectorExpanded, animate: false);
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
        Closed += (_, _) => _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(MainViewModel.IsInspectorExpanded), StringComparison.Ordinal))
        {
            ApplyInspectorDrawerState(_viewModel.IsInspectorExpanded, animate: _settings.EnableAnimations);
        }
    }

    private void ApplyInspectorDrawerState(bool expanded, bool animate)
    {
        if (InspectorDrawerHost is null || InspectorSlideTransform is null || InspectorChevronRotate is null)
        {
            return;
        }

        var targetHeight = expanded ? InspectorExpandedHeight : 0.0;
        var targetAngle = expanded ? 180.0 : 0.0;

        if (!animate)
        {
            InspectorDrawerHost.BeginAnimation(HeightProperty, null);
            InspectorDrawerHost.BeginAnimation(OpacityProperty, null);
            InspectorSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, null);
            InspectorChevronRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, null);
            InspectorDrawerHost.Height = targetHeight;
            InspectorDrawerHost.Opacity = expanded ? 1.0 : 0.0;
            InspectorSlideTransform.Y = 0.0;
            InspectorChevronRotate.Angle = targetAngle;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(expanded ? 240 : 190);
        var ease = new CubicEase { EasingMode = expanded ? EasingMode.EaseOut : EasingMode.EaseIn };

        // Slide-up expansion: height grows upward from the bottom edge while content slides from +28px -> 0px.
        var heightAnim = new DoubleAnimation(targetHeight, duration) { EasingFunction = ease };
        var slideAnim = new DoubleAnimation(expanded ? 28.0 : 0.0, expanded ? 0.0 : 22.0, duration) { EasingFunction = ease };
        var opacityAnim = new DoubleAnimation(expanded ? 1.0 : 0.0, duration) { EasingFunction = ease };
        var chevronAnim = new DoubleAnimation(targetAngle, TimeSpan.FromMilliseconds(200)) { EasingFunction = ease };

        InspectorDrawerHost.BeginAnimation(HeightProperty, heightAnim);
        InspectorSlideTransform.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slideAnim);
        InspectorDrawerHost.BeginAnimation(OpacityProperty, opacityAnim);
        InspectorChevronRotate.BeginAnimation(System.Windows.Media.RotateTransform.AngleProperty, chevronAnim);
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
