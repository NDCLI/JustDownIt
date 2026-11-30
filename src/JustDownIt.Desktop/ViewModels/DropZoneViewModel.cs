using CommunityToolkit.Mvvm.ComponentModel;
using JustDownIt.Core.Eco;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class DropZoneViewModel : ObservableObject
{
    private readonly IWindowNavigator _navigator;

    [ObservableProperty]
    private string _statusText = "Drop URL here";

    public DropZoneViewModel(IWindowNavigator navigator)
    {
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
    }

    public void HandleDroppedText(string? text)
    {
        var urls = ClipboardUrlParser.ExtractDownloadableUrls(text);
        if (urls.Count == 0)
        {
            StatusText = "No valid URL";
            return;
        }

        StatusText = "Captured!";
        _navigator.ShowAddDownloadDialog(urls[0]);
    }
}
