using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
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

    // Smooth inertial pixel scrolling state for DownloadsGrid
    private ScrollViewer? _gridScrollViewer;
    private double _smoothTargetOffset;
    private bool _smoothScrollActive;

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
            UpdateBulkColumnVisibility();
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
        Closed += (_, _) =>
        {
            StopSmoothScroll();
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        };
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (string.Equals(e.PropertyName, nameof(MainViewModel.IsInspectorExpanded), StringComparison.Ordinal))
        {
            ApplyInspectorDrawerState(_viewModel.IsInspectorExpanded, animate: _settings.EnableAnimations);
        }
        else if (string.Equals(e.PropertyName, nameof(MainViewModel.IsBulkSelectionMode), StringComparison.Ordinal))
        {
            UpdateBulkColumnVisibility();
        }
    }

    private void UpdateBulkColumnVisibility()
    {
        if (BulkCheckColumn is null)
        {
            return;
        }

        BulkCheckColumn.Visibility = _viewModel.IsBulkSelectionMode
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnRowCheckBoxClicked(object sender, RoutedEventArgs e)
    {
        _viewModel.NotifyRowCheckedChanged();
        e.Handled = true;
    }

    private void OnDownloadsGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            _viewModel.SelectAllVisibleCommand.Execute(null);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _viewModel.IsBulkSelectionMode)
        {
            _viewModel.ClearSelectionCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnDownloadsGridPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Do not hijack mouse wheel when scrolling inside a nested ScrollViewer (e.g. expanded segment cards).
        if (IsInsideNestedScrollViewer(e.OriginalSource as DependencyObject, DownloadsGrid))
        {
            return;
        }

        _gridScrollViewer ??= FindVisualChild<ScrollViewer>(DownloadsGrid);
        if (_gridScrollViewer is null || _gridScrollViewer.ScrollableHeight <= 0)
        {
            return;
        }

        // Smooth pixel delta: ~78px per standard wheel notch (delta = 120)
        var deltaPixels = -(e.Delta / 120.0) * 78.0;
        var baseOffset = _smoothScrollActive ? _smoothTargetOffset : _gridScrollViewer.VerticalOffset;
        _smoothTargetOffset = Math.Clamp(baseOffset + deltaPixels, 0.0, _gridScrollViewer.ScrollableHeight);

        if (!_settings.EnableAnimations)
        {
            _gridScrollViewer.ScrollToVerticalOffset(_smoothTargetOffset);
            e.Handled = true;
            return;
        }

        if (!_smoothScrollActive)
        {
            _smoothScrollActive = true;
            CompositionTarget.Rendering += OnSmoothScrollFrame;
        }

        e.Handled = true;
    }

    private void OnSmoothScrollFrame(object? sender, EventArgs e)
    {
        if (_gridScrollViewer is null)
        {
            StopSmoothScroll();
            return;
        }

        var current = _gridScrollViewer.VerticalOffset;
        var diff = _smoothTargetOffset - current;
        if (Math.Abs(diff) < 0.6)
        {
            _gridScrollViewer.ScrollToVerticalOffset(_smoothTargetOffset);
            StopSmoothScroll();
            return;
        }

        // Smooth 60fps exponential damping for silky WinUI-like inertia
        _gridScrollViewer.ScrollToVerticalOffset(current + (diff * 0.24));
    }

    private void StopSmoothScroll()
    {
        if (_smoothScrollActive)
        {
            _smoothScrollActive = false;
            CompositionTarget.Rendering -= OnSmoothScrollFrame;
        }
    }

    private static bool IsInsideNestedScrollViewer(DependencyObject? source, DependencyObject gridRoot)
    {
        var current = source;
        while (current is not null && !ReferenceEquals(current, gridRoot))
        {
            if (current is ScrollViewer sv &&
                !ReferenceEquals(VisualTreeHelper.GetParent(sv), gridRoot) &&
                sv.ScrollableHeight > 0 &&
                !string.Equals(sv.Name, "DG_ScrollViewer", StringComparison.Ordinal))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                return typed;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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
            InspectorSlideTransform.BeginAnimation(TranslateTransform.YProperty, null);
            InspectorChevronRotate.BeginAnimation(RotateTransform.AngleProperty, null);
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
        InspectorSlideTransform.BeginAnimation(TranslateTransform.YProperty, slideAnim);
        InspectorDrawerHost.BeginAnimation(OpacityProperty, opacityAnim);
        InspectorChevronRotate.BeginAnimation(RotateTransform.AngleProperty, chevronAnim);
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
