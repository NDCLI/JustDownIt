using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class MediaDownloadViewModel : ObservableObject
{
    private readonly IMediaEngine _mediaEngine;
    private readonly PortableSettings _settings;
    private string? _browserCookies;
    private string? _browserReferer;
    private string? _browserUserAgent;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _mediaTitle = string.Empty;

    [ObservableProperty]
    private string _saveDirectory = string.Empty;

    [ObservableProperty]
    private MediaFormatOption? _selectedFormat;

    [ObservableProperty]
    private string _selectedAudioExtract = "None";

    [ObservableProperty]
    private bool _embedSubtitles;

    [ObservableProperty]
    private string _subtitleLanguages = "en,vi";

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private string? _statusMessage;

    public MediaDownloadViewModel(IMediaEngine mediaEngine, PortableSettings settings)
    {
        _mediaEngine = mediaEngine ?? throw new ArgumentNullException(nameof(mediaEngine));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _saveDirectory = _settings.DefaultDownloadDirectory;
    }

    public ObservableCollection<MediaFormatOption> Formats { get; } = [];
    public IReadOnlyList<string> AudioExtractOptions { get; } = ["None", "mp3", "flac", "m4a"];

    public event EventHandler<bool>? CloseRequested;

    public void InitializeFromBrowser(BrowserMediaDownloadRequestedEventArgs args)
    {
        ArgumentNullException.ThrowIfNull(args);
        Url = args.Url;
        if (!string.IsNullOrWhiteSpace(args.Title))
        {
            MediaTitle = args.Title;
        }

        _browserCookies = args.Cookies;
        _browserReferer = args.Referer;
        _browserUserAgent = args.UserAgent;
    }

    [RelayCommand]
    private async Task ProbeAsync()
    {
        if (string.IsNullOrWhiteSpace(Url))
        {
            StatusMessage = "Enter a video/audio page URL.";
            return;
        }

        IsBusy = true;
        StatusMessage = "Probing formats via yt-dlp...";
        try
        {
            var info = await _mediaEngine.ProbeFormatsAsync(Url.Trim());
            MediaTitle = info.Title;
            Formats.Clear();
            foreach (var f in info.Formats)
            {
                Formats.Add(f);
            }

            SelectedFormat = Formats.FirstOrDefault();
            StatusMessage = $"Found {Formats.Count} formats.";
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task DownloadAsync()
    {
        if (string.IsNullOrWhiteSpace(Url))
        {
            StatusMessage = "Enter a valid URL.";
            return;
        }

        IsBusy = true;
        StatusMessage = "Downloading media...";
        try
        {
            var audioFmt = string.Equals(SelectedAudioExtract, "None", StringComparison.OrdinalIgnoreCase)
                ? null
                : SelectedAudioExtract;

            await _mediaEngine.DownloadMediaAsync(new MediaDownloadRequest(
                Url: Url.Trim(),
                SaveDirectory: string.IsNullOrWhiteSpace(SaveDirectory) ? _settings.DefaultDownloadDirectory : SaveDirectory.Trim(),
                FormatId: SelectedFormat?.FormatId,
                AudioExtractFormat: audioFmt,
                EmbedSubtitles: EmbedSubtitles,
                SubtitleLanguages: SubtitleLanguages,
                Cookies: _browserCookies,
                Referer: _browserReferer,
                UserAgent: _browserUserAgent));

            CloseRequested?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            StatusMessage = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(this, false);
}
