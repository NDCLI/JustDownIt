using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.Resources;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is Visibility.Collapsed;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not true;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isNullOrEmpty = value is string text
            ? string.IsNullOrWhiteSpace(text)
            : value is null;

        var invert = parameter is string p && string.Equals(p, "Invert", StringComparison.OrdinalIgnoreCase);
        var visible = invert ? isNullOrEmpty : !isNullOrEmpty;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ChunkStateToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush CompletedBrush = CreateFrozen(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush ActiveBrush = CreateFrozen(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush FailedBrush = CreateFrozen(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush PendingBrush = CreateFrozen(Color.FromRgb(75, 85, 99));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            ChunkState.Completed => CompletedBrush,
            ChunkState.Active => ActiveBrush,
            ChunkState.Failed => FailedBrush,
            _ => PendingBrush
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

public sealed class StatusToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush DownloadingBrush = CreateFrozen(Color.FromRgb(59, 130, 246));
    private static readonly SolidColorBrush CompletedBrush = CreateFrozen(Color.FromRgb(34, 197, 94));
    private static readonly SolidColorBrush PausedBrush = CreateFrozen(Color.FromRgb(245, 158, 11));
    private static readonly SolidColorBrush ProcessingBrush = CreateFrozen(Color.FromRgb(139, 92, 246));
    private static readonly SolidColorBrush FailedBrush = CreateFrozen(Color.FromRgb(239, 68, 68));
    private static readonly SolidColorBrush NeutralBrush = CreateFrozen(Color.FromRgb(107, 114, 128));

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            DownloadStatus.Downloading or DownloadStatus.Probing => DownloadingBrush,
            DownloadStatus.Completed => CompletedBrush,
            DownloadStatus.Paused or DownloadStatus.Queued => PausedBrush,
            DownloadStatus.Verifying or DownloadStatus.PostProcessing or DownloadStatus.Seeding => ProcessingBrush,
            DownloadStatus.Failed => FailedBrush,
            _ => NeutralBrush
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

public sealed class ZeroToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int count && count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class HexToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is string hex && !string.IsNullOrWhiteSpace(hex))
        {
            try
            {
                if (ColorConverter.ConvertFromString(hex.Trim()) is Color c)
                {
                    var b = new SolidColorBrush(c);
                    b.Freeze();
                    return b;
                }
            }
            catch (FormatException)
            {
                // Ignore invalid color string.
            }
        }

        return Brushes.DodgerBlue;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
