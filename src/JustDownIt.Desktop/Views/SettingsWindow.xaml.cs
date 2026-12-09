using System.IO;
using System.Windows;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Win32;

namespace JustDownIt.Desktop.Views;

public partial class SettingsWindow : AppFluentWindow
{
    private readonly SettingsViewModel _viewModel;
    private readonly ThemeManagerService _themeManager;
    private bool _saved;

    public SettingsWindow(SettingsViewModel viewModel, ThemeManagerService themeManager)
    {
        InitializeComponent();
        _viewModel = viewModel;
        _themeManager = themeManager;
        DataContext = _viewModel;

        _viewModel.CloseRequested += OnCloseRequested;
        SourceInitialized += (_, _) => _themeManager.ApplyToWindow(this);
        Loaded += (_, _) =>
        {
            _ = _viewModel.CheckMediaToolsCommand.ExecuteAsync(null);
            _ = _viewModel.RefreshDetectedBrowsersCommand.ExecuteAsync(null);
        };
        Closed += (_, _) =>
        {
            _viewModel.CloseRequested -= OnCloseRequested;
            if (!_saved)
            {
                _viewModel.RevertPreview();
            }

            _viewModel.Dispose();
        };
    }

    private void OnBrowseCategoryFolderClicked(object sender, RoutedEventArgs e)
    {
        var key = (sender as FrameworkElement)?.Tag as string ?? "Default";
        var current = key switch
        {
            "Video" => _viewModel.DefaultVideoFolder,
            "Audio" => _viewModel.DefaultAudioFolder,
            "Documents" => _viewModel.DefaultDocumentsFolder,
            "Archives" => _viewModel.DefaultArchivesFolder,
            "Programs" => _viewModel.DefaultProgramsFolder,
            "Other" => _viewModel.DefaultOtherFolder,
            "AutoMove" => _viewModel.AutoMoveCompletedDirectory,
            "CustomPostProcess" => _viewModel.EditPostRuleTargetDir,
            _ => _viewModel.DefaultDownloadDirectory
        };

        var initial = !string.IsNullOrWhiteSpace(current) && Directory.Exists(current)
            ? current
            : (Directory.Exists(_viewModel.DefaultDownloadDirectory)
                ? _viewModel.DefaultDownloadDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        var dialog = new OpenFolderDialog { InitialDirectory = initial };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        switch (key)
        {
            case "Video": _viewModel.DefaultVideoFolder = dialog.FolderName; break;
            case "Audio": _viewModel.DefaultAudioFolder = dialog.FolderName; break;
            case "Documents": _viewModel.DefaultDocumentsFolder = dialog.FolderName; break;
            case "Archives": _viewModel.DefaultArchivesFolder = dialog.FolderName; break;
            case "Programs": _viewModel.DefaultProgramsFolder = dialog.FolderName; break;
            case "Other": _viewModel.DefaultOtherFolder = dialog.FolderName; break;
            case "AutoMove": _viewModel.AutoMoveCompletedDirectory = dialog.FolderName; break;
            case "CustomPostProcess": _viewModel.EditPostRuleTargetDir = dialog.FolderName; break;
            default: _viewModel.DefaultDownloadDirectory = dialog.FolderName; break;
        }
    }

    private void OnCloseRequested(object? sender, bool saved)
    {
        void ApplyClose()
        {
            _saved = saved;
            try
            {
                DialogResult = saved;
            }
            catch (InvalidOperationException)
            {
                // Window not shown modally or already closing.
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
}
