using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class TaskbarMiniWidgetWindow : Window
{
    private readonly MiniWidgetViewModel _viewModel;
    private readonly DispatcherTimer _shellSyncTimer;
    private bool _suppressedForFullscreen;

    public TaskbarMiniWidgetWindow(MiniWidgetViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        _shellSyncTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _shellSyncTimer.Tick += (_, _) => SyncShellPositionAndFullscreen();

        SourceInitialized += (_, _) =>
        {
            Win32WindowHelper.ApplyToolWindowNoActivate(this);
            UpdateDockPosition();
        };

        IsVisibleChanged += OnVisibleChanged;
        Closed += (_, _) => _shellSyncTimer.Stop();
    }

    private void OnVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (IsVisible)
        {
            UpdateDockPosition();
            _shellSyncTimer.Start();
        }
        else if (!_suppressedForFullscreen)
        {
            _shellSyncTimer.Stop();
        }
    }

    private void SyncShellPositionAndFullscreen()
    {
        var fullscreen = TaskbarInterop.IsFullscreenAppActive();
        if (fullscreen)
        {
            if (IsVisible)
            {
                _suppressedForFullscreen = true;
                Hide();
            }

            return;
        }

        if (_suppressedForFullscreen)
        {
            _suppressedForFullscreen = false;
            Show();
        }

        if (IsVisible)
        {
            UpdateDockPosition();
        }
    }

    private void UpdateDockPosition()
    {
        var info = TaskbarInterop.GetTaskbarInfo();
        var pos = TaskbarMiniWidgetGeometry.CalculatePositionDip(info, Width, Height);
        Left = pos.Left;
        Top = pos.Top;
    }

    private void OnWidgetClicked(object sender, MouseButtonEventArgs e)
    {
        for (DependencyObject? current = e.OriginalSource as DependencyObject;
             current is not null;
             current = VisualTreeHelper.GetParent(current))
        {
            if (current is ButtonBase)
            {
                return;
            }
        }

        _viewModel.ToggleFlyoutCommand.Execute(null);
    }
}
