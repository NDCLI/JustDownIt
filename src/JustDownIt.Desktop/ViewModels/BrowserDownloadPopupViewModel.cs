using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class BrowserDownloadPopupViewModel : ObservableObject, IDisposable
{
    public const double DefaultBaselineBytesPerSecond = 10.0 * 1024.0 * 1024.0; // 10 MB/s baseline estimate

    private readonly IDownloadEngine _engine;
    private readonly IEnumerable<IDownloadProtocolHandler> _protocolHandlers;
    private readonly ICategorizationService _categorizer;
    private readonly PortableSettings _settings;
    private readonly ILocalizationService _localization;

    private IReadOnlyDictionary<string, string>? _headers;
    private string? _cookies;
    private bool _userEditedSaveDir;
    private bool _userEditedFilename;
    private CancellationTokenSource? _probeCts;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _filename = string.Empty;

    [ObservableProperty]
    private string _saveDirectory = string.Empty;

    [ObservableProperty]
    private string _category = "General";

    [ObservableProperty]
    private long _totalBytes = -1;

    [ObservableProperty]
    private string _fileSizeDisplay = string.Empty;

    [ObservableProperty]
    private string _estimatedTimeDisplay = string.Empty;

    [ObservableProperty]
    private bool _isProbing;

    [ObservableProperty]
    private bool _isSubmitting;

    [ObservableProperty]
    private string? _errorMessage;

    public BrowserDownloadPopupViewModel(
        IDownloadEngine engine,
        IEnumerable<IDownloadProtocolHandler> protocolHandlers,
        ICategorizationService categorizer,
        PortableSettings settings,
        ILocalizationService? localizationService = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _protocolHandlers = protocolHandlers ?? throw new ArgumentNullException(nameof(protocolHandlers));
        _categorizer = categorizer ?? throw new ArgumentNullException(nameof(categorizer));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _localization = localizationService ?? LocalizationManager.Instance;

        SaveDirectory = _settings.DefaultDownloadDirectory;
        FileSizeDisplay = _localization.Get("BrowserPopup_Unknown");
        EstimatedTimeDisplay = _localization.Get("BrowserPopup_Unknown");
    }

    public event EventHandler<bool>? CloseRequested;

    partial void OnSaveDirectoryChanged(string value)
    {
        if (!IsProbing)
        {
            _userEditedSaveDir = true;
        }
    }

    partial void OnFilenameChanged(string value)
    {
        if (!IsProbing)
        {
            _userEditedFilename = true;
        }
    }

    public async Task InitializeAsync(BrowserDownloadInterceptedEventArgs args, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(args);

        _headers = args.Headers;
        _cookies = args.Cookies;
        ErrorMessage = null;

        Url = args.Url;
        _userEditedFilename = false;
        _userEditedSaveDir = false;

        Filename = HttpProtocolHandler.EnsureExtensionFromMimeType(args.Filename, args.MimeType);
        Category = string.IsNullOrWhiteSpace(args.Category) ? "General" : args.Category;
        SaveDirectory = string.IsNullOrWhiteSpace(args.SaveDirectory)
            ? _settings.DefaultDownloadDirectory
            : args.SaveDirectory;

        // Reset flags after initial programmatic assignment
        _userEditedFilename = false;
        _userEditedSaveDir = false;

        UpdateSizeAndEta(args.ReportedFileSize);

        if (!Uri.TryCreate(args.Url, UriKind.Absolute, out var uri))
        {
            return;
        }

        var handler = _protocolHandlers.FirstOrDefault(h => h.CanHandle(uri));
        if (handler is null)
        {
            return;
        }

        IsProbing = true;
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _probeCts.CancelAfter(TimeSpan.FromSeconds(6));
        var probeToken = _probeCts.Token;
        try
        {
            var probe = await handler.ProbeAsync(
                new DownloadRequest
                {
                    Url = args.Url,
                    SaveDirectory = SaveDirectory,
                    Filename = args.HasAuthoritativeFilename && !HttpProtocolHandler.IsGenericOrExtensionlessName(args.Filename)
                        ? args.Filename
                        : null,
                    Headers = _headers,
                    Cookies = _cookies
                },
                probeToken);

            if (!_userEditedFilename && !string.IsNullOrWhiteSpace(probe.SuggestedFilename))
            {
                var probedName = HttpProtocolHandler.EnsureExtensionFromMimeType(
                    probe.SuggestedFilename,
                    probe.MimeType ?? args.MimeType);

                if (!args.HasAuthoritativeFilename || !HttpProtocolHandler.IsGenericOrExtensionlessName(probedName))
                {
                    Filename = probedName;
                    _userEditedFilename = false;
                }

                var resolvedCat = await _categorizer
                    .ResolveAsync(Filename, uri, _settings.DefaultDownloadDirectory, probeToken);
                Category = resolvedCat.CategoryName;
                if (!_userEditedSaveDir)
                {
                    SaveDirectory = resolvedCat.TargetDirectory;
                    _userEditedSaveDir = false;
                }
            }

            if (probe.TotalBytes > 0)
            {
                UpdateSizeAndEta(probe.TotalBytes);
            }
        }
        catch (Exception)
        {
            // Keep prefilled browser metadata gracefully if server blocks HEAD/Range probe or user clicked Download.
        }
        finally
        {
            IsProbing = false;
        }
    }

    public static string FormatEstimatedTime(long totalBytes, double referenceBytesPerSecond)
    {
        if (totalBytes <= 0 || referenceBytesPerSecond <= 1.0)
        {
            return LocalizationManager.Instance.Get("BrowserPopup_Unknown");
        }

        var seconds = Math.Max(1, (int)Math.Ceiling(totalBytes / referenceBytesPerSecond));
        var ts = TimeSpan.FromSeconds(seconds);
        var durationText = ts.TotalHours >= 1.0
            ? ts.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : ts.ToString(@"mm\:ss", CultureInfo.InvariantCulture);

        var rateText = DownloadRowViewModel.FormatSpeed(referenceBytesPerSecond);
        return $"~ {durationText} ({rateText})";
    }

    private void UpdateSizeAndEta(long totalBytes)
    {
        TotalBytes = totalBytes;
        FileSizeDisplay = totalBytes > 0
            ? DownloadRowViewModel.FormatBytes(totalBytes)
            : _localization.Get("BrowserPopup_Unknown");

        var rateBps = _settings.GlobalSpeedLimitBps > 0
            ? _settings.GlobalSpeedLimitBps
            : DefaultBaselineBytesPerSecond;

        EstimatedTimeDisplay = totalBytes > 0
            ? FormatEstimatedTime(totalBytes, rateBps)
            : _localization.Get("BrowserPopup_Unknown");
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (IsSubmitting)
        {
            return;
        }

        _probeCts?.Cancel();
        ErrorMessage = null;
        if (string.IsNullOrWhiteSpace(Url) || !Uri.TryCreate(Url.Trim(), UriKind.Absolute, out _))
        {
            ErrorMessage = _localization.Get("BrowserPopup_InvalidUrl");
            return;
        }

        var targetDir = string.IsNullOrWhiteSpace(SaveDirectory)
            ? _settings.DefaultDownloadDirectory
            : SaveDirectory.Trim();

        IsSubmitting = true;
        try
        {
            await _engine.EnqueueAsync(new DownloadRequest
            {
                Url = Url.Trim(),
                SaveDirectory = targetDir,
                Filename = string.IsNullOrWhiteSpace(Filename) ? null : Filename.Trim(),
                Category = string.IsNullOrWhiteSpace(Category) ? "General" : Category.Trim(),
                MaxConnections = _settings.DefaultMaxConnections,
                Headers = _headers,
                Cookies = _cookies,
                AutoStart = true
            });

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
    private void Cancel()
    {
        _probeCts?.Cancel();
        CloseRequested?.Invoke(this, false);
    }

    public void Dispose()
    {
        _probeCts?.Cancel();
        _probeCts?.Dispose();
        _probeCts = null;
    }
}
