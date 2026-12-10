using System.Windows;
using System.Windows.Input;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;

namespace JustDownIt.Desktop.Views;

public partial class DonateWindow : AppFluentWindow
{
    private readonly DonateViewModel _viewModel;

    public DonateWindow(DonateViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;

        SourceInitialized += (_, _) => themeManager.ApplyToWindow(this);
        Closed += (_, _) => _viewModel.Dispose();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
