using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.Controls;

public partial class ModeSwitcherControl : UserControl
{
    private static readonly Duration SlideDuration = new(TimeSpan.FromMilliseconds(240));
    private bool _hasPositionedOnce;

    public static readonly DependencyProperty SelectedModeProperty = DependencyProperty.Register(
        nameof(SelectedMode),
        typeof(DownloadPerformanceMode),
        typeof(ModeSwitcherControl),
        new FrameworkPropertyMetadata(
            DownloadPerformanceMode.Auto,
            FrameworkPropertyMetadataOptions.BindsTwoWayByDefault,
            OnSelectedModeChanged));

    public static readonly DependencyProperty ModeSelectedCommandProperty = DependencyProperty.Register(
        nameof(ModeSelectedCommand),
        typeof(ICommand),
        typeof(ModeSwitcherControl),
        new PropertyMetadata(null));

    public static readonly DependencyProperty AutoTooltipProperty = DependencyProperty.Register(
        nameof(AutoTooltip),
        typeof(string),
        typeof(ModeSwitcherControl),
        new PropertyMetadata(string.Empty));

    public ModeSwitcherControl()
    {
        InitializeComponent();

        // Unique radio group per control instance so MainWindow and SettingsWindow never collide.
        var groupName = $"ModeSwitch_{Guid.NewGuid():N}";
        BtnEco.GroupName = groupName;
        BtnBalance.GroupName = groupName;
        BtnTurbo.GroupName = groupName;
        BtnHeavy24x7.GroupName = groupName;
        BtnAuto.GroupName = groupName;

        Loaded += (_, _) =>
        {
            SyncCheckedButtons(SelectedMode);
            MoveCapsuleToMode(SelectedMode, animate: false);
        };
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true)
            {
                SyncCheckedButtons(SelectedMode);
                MoveCapsuleToMode(SelectedMode, animate: false);
            }
        };
        SizeChanged += (_, _) => MoveCapsuleToMode(SelectedMode, animate: false);
        ButtonsPanel.SizeChanged += (_, _) => MoveCapsuleToMode(SelectedMode, animate: false);
    }

    public DownloadPerformanceMode SelectedMode
    {
        get => (DownloadPerformanceMode)GetValue(SelectedModeProperty);
        set => SetValue(SelectedModeProperty, value);
    }

    public ICommand? ModeSelectedCommand
    {
        get => (ICommand?)GetValue(ModeSelectedCommandProperty);
        set => SetValue(ModeSelectedCommandProperty, value);
    }

    public string AutoTooltip
    {
        get => (string)GetValue(AutoTooltipProperty);
        set => SetValue(AutoTooltipProperty, value);
    }

    private static void OnSelectedModeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ModeSwitcherControl control && e.NewValue is DownloadPerformanceMode mode)
        {
            control.SyncCheckedButtons(mode);
            control.MoveCapsuleToMode(mode, animate: control._hasPositionedOnce);
        }
    }

    private void OnModeButtonClick(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton btn || btn.Tag is not string modeName)
        {
            return;
        }

        if (!Enum.TryParse<DownloadPerformanceMode>(modeName, ignoreCase: true, out var mode))
        {
            return;
        }

        SelectedMode = mode;
        if (ModeSelectedCommand is { } cmd && cmd.CanExecute(modeName))
        {
            cmd.Execute(modeName);
        }
    }

    private void SyncCheckedButtons(DownloadPerformanceMode mode)
    {
        BtnEco.IsChecked = mode == DownloadPerformanceMode.Eco;
        BtnBalance.IsChecked = mode == DownloadPerformanceMode.Balance;
        BtnTurbo.IsChecked = mode == DownloadPerformanceMode.Turbo;
        BtnHeavy24x7.IsChecked = mode == DownloadPerformanceMode.Heavy24x7;
        BtnAuto.IsChecked = mode == DownloadPerformanceMode.Auto;
    }

    private RadioButton GetButtonForMode(DownloadPerformanceMode mode) => mode switch
    {
        DownloadPerformanceMode.Eco => BtnEco,
        DownloadPerformanceMode.Balance => BtnBalance,
        DownloadPerformanceMode.Turbo => BtnTurbo,
        DownloadPerformanceMode.Heavy24x7 => BtnHeavy24x7,
        _ => BtnAuto
    };

    public static Color GetColorForMode(DownloadPerformanceMode mode) => mode switch
    {
        DownloadPerformanceMode.Eco => Color.FromRgb(0x0D, 0x94, 0x88),
        DownloadPerformanceMode.Balance => Color.FromRgb(0x16, 0xA3, 0x4A),
        DownloadPerformanceMode.Turbo => Color.FromRgb(0x25, 0x63, 0xEB),
        DownloadPerformanceMode.Heavy24x7 => Color.FromRgb(0xD9, 0x77, 0x06),
        _ => Color.FromRgb(0x7C, 0x3A, 0xED)
    };

    private void MoveCapsuleToMode(DownloadPerformanceMode mode, bool animate)
    {
        if (!IsLoaded || !IsVisible)
        {
            return;
        }

        var targetBtn = GetButtonForMode(mode);
        if (targetBtn.ActualWidth <= 0 || TrackGrid.ActualWidth <= 0 || !TrackGrid.IsAncestorOf(targetBtn))
        {
            // Never loop on Dispatcher.BeginInvoke; SizeChanged / IsVisibleChanged will position the capsule once laid out.
            return;
        }

        var relativePos = targetBtn.TranslatePoint(new Point(0, 0), TrackGrid);
        var targetX = Math.Max(0, relativePos.X);
        var targetWidth = targetBtn.ActualWidth;
        var targetColor = GetColorForMode(mode);

        if (!animate)
        {
            ActiveCapsuleTransform.BeginAnimation(TranslateTransform.XProperty, null);
            ActiveCapsule.BeginAnimation(WidthProperty, null);
            ActiveCapsuleBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);

            ActiveCapsuleTransform.X = targetX;
            ActiveCapsule.Width = targetWidth;
            ActiveCapsuleBrush.Color = targetColor;
            _hasPositionedOnce = true;
            return;
        }

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slideAnim = new DoubleAnimation(targetX, SlideDuration) { EasingFunction = ease };
        var widthAnim = new DoubleAnimation(targetWidth, SlideDuration) { EasingFunction = ease };
        var colorAnim = new ColorAnimation(targetColor, SlideDuration) { EasingFunction = ease };

        ActiveCapsuleTransform.BeginAnimation(TranslateTransform.XProperty, slideAnim);
        ActiveCapsule.BeginAnimation(WidthProperty, widthAnim);
        ActiveCapsuleBrush.BeginAnimation(SolidColorBrush.ColorProperty, colorAnim);
        _hasPositionedOnce = true;
    }
}
