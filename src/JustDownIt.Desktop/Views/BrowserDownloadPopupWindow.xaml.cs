using System.IO;
using System.Windows;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Win32;

namespace JustDownIt.Desktop.Views;

public partial class BrowserDownloadPopupWindow : AppFluentWindow
{
    public BrowserDownloadPopupWindow(BrowserDownloadPopupViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        DataContext = viewModel;
        themeManager.ApplyToWindow(this);
        viewModel.CloseRequested += OnCloseRequested;
        Closed += (_, _) =>
        {
            viewModel.CloseRequested -= OnCloseRequested;
            viewModel.Dispose();
        };
    }

    private void OnCloseRequested(object? sender, bool confirmed)
    {
        void ApplyClose()
        {
            if (DataContext is BrowserDownloadPopupViewModel vm)
            {
                vm.CloseRequested -= OnCloseRequested;
            }

            Close();
        }

        if (Dispatcher.CheckAccess())
        {
            ApplyClose();
        }
        else
        {
            _ = Dispatcher.BeginInvoke(ApplyClose);
        }
    }

    private void OnBrowseFolderClicked(object sender, RoutedEventArgs e)
    {
        if (DataContext is not BrowserDownloadPopupViewModel vm)
        {
            return;
        }

        var dialog = new OpenFolderDialog
        {
            InitialDirectory = Directory.Exists(vm.SaveDirectory)
                ? vm.SaveDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            vm.SaveDirectory = dialog.FolderName;
        }
    }
}
