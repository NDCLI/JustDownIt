using System.Globalization;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Desktop.Localization;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class RefreshAddressViewModel : ObservableObject
{
    private readonly IDownloadEngine _engine;
    private readonly IDownloadRepository _downloadRepository;
    private readonly ILocalizationService _localization;
    private string _downloadId = string.Empty;

    [ObservableProperty]
    private string _filename = string.Empty;

    [ObservableProperty]
    private string _progressSummary = string.Empty;

    [ObservableProperty]
    private string _newUrl = string.Empty;

    [ObservableProperty]
    private string _cookies = string.Empty;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _isSubmitting;

    public RefreshAddressViewModel(
        IDownloadEngine engine,
        IDownloadRepository downloadRepository,
        ILocalizationService? localizationService = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _downloadRepository = downloadRepository ?? throw new ArgumentNullException(nameof(downloadRepository));
        _localization = localizationService ?? LocalizationManager.Instance;
    }

    public event EventHandler<bool>? CloseRequested;

    public async Task LoadAsync(string downloadId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        _downloadId = downloadId;
        ErrorMessage = null;

        var item = await _downloadRepository.GetByIdAsync(downloadId);
        if (item is null)
        {
            ErrorMessage = _localization.Get("Refresh_TaskNotFound");
            return;
        }

        Filename = item.Filename;
        NewUrl = item.Url;
        Cookies = item.CookiesJson ?? string.Empty;

        var downloadedDisplay = DownloadRowViewModel.FormatBytes(item.DownloadedBytes);
        var totalDisplay = item.TotalBytes > 0 ? DownloadRowViewModel.FormatBytes(item.TotalBytes) : "?";
        ProgressSummary = string.Format(
            CultureInfo.CurrentCulture,
            _localization.Get("Refresh_ProgressInfo"),
            downloadedDisplay,
            totalDisplay);
    }

    [RelayCommand]
    private void PasteFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsText())
            {
                var text = Clipboard.GetText().Trim();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    NewUrl = text;
                    ErrorMessage = null;
                }
            }
        }
        catch (Exception)
        {
            // Ignore clipboard lock contention.
        }
    }

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        if (IsSubmitting)
        {
            return;
        }

        ErrorMessage = null;
        var candidate = NewUrl?.Trim() ?? string.Empty;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var uri) ||
            !(string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(uri.Scheme, Uri.UriSchemeFtp, StringComparison.OrdinalIgnoreCase) ||
              string.Equals(uri.Scheme, "ftps", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(uri.Scheme, "sftp", StringComparison.OrdinalIgnoreCase)))
        {
            ErrorMessage = _localization.Get("Refresh_InvalidUrl");
            return;
        }

        IsSubmitting = true;
        try
        {
            var updatedCookies = string.IsNullOrWhiteSpace(Cookies) ? null : Cookies.Trim();
            await _engine.RefreshDownloadUrlAsync(_downloadId, uri.AbsoluteUri, newHeaders: null, cookies: updatedCookies);
            CloseRequested?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
        }
        finally
        {
            IsSubmitting = false;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
