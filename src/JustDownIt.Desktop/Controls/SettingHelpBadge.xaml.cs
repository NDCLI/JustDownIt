using System.Windows;
using System.Windows.Controls;

namespace JustDownIt.Desktop.Controls;

public partial class SettingHelpBadge : UserControl
{
    public static readonly DependencyProperty TitleProperty = DependencyProperty.Register(
        nameof(Title),
        typeof(string),
        typeof(SettingHelpBadge),
        new PropertyMetadata(string.Empty, OnTitleChanged));

    public static readonly DependencyProperty DescriptionProperty = DependencyProperty.Register(
        nameof(Description),
        typeof(string),
        typeof(SettingHelpBadge),
        new PropertyMetadata(string.Empty));

    private static readonly DependencyPropertyKey HasTitlePropertyKey = DependencyProperty.RegisterReadOnly(
        nameof(HasTitle),
        typeof(bool),
        typeof(SettingHelpBadge),
        new PropertyMetadata(false));

    public static readonly DependencyProperty HasTitleProperty = HasTitlePropertyKey.DependencyProperty;

    public SettingHelpBadge()
    {
        InitializeComponent();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public string Description
    {
        get => (string)GetValue(DescriptionProperty);
        set => SetValue(DescriptionProperty, value);
    }

    public bool HasTitle => (bool)GetValue(HasTitleProperty);

    private static void OnTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is SettingHelpBadge badge)
        {
            badge.SetValue(HasTitlePropertyKey, !string.IsNullOrWhiteSpace(e.NewValue as string));
        }
    }

    private void OnHelpButtonClick(object sender, RoutedEventArgs e)
    {
        HelpPopup.IsOpen = !HelpPopup.IsOpen;
    }
}
