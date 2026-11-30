namespace JustDownIt.Desktop.Services;

public interface IWindowNavigator
{
    void ShowMainWindow();
    void ShowAddDownloadDialog(string? prefilledUrl = null);
    void ShowSettingsWindow();
    void ShowTaskDetailsWindow(string downloadId);
    void SetMiniWidgetVisible(bool visible);
    void SetDropZoneVisible(bool visible);
    void OpenFile(string filePath);
    void OpenContainingFolder(string filePath);
}
