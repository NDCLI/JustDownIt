using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class AddDownloadViewModel : ObservableObject
{
    private readonly IDownloadEngine _engine;
    private readonly PortableSettings _settings;
    private readonly ICategorizationService? _categorizationService;
    private bool _userEditedSaveDirectory;
    private bool _isAutoUpdatingDirectory;

    [ObservableProperty]
    private string _url = string.Empty;

    [ObservableProperty]
    private string _saveDirectory = string.Empty;

    [ObservableProperty]
    private string _filename = string.Empty;

    [ObservableProperty]
    private int _maxConnections = 8;

    [ObservableProperty]
    private long _speedLimitKbps;

    [ObservableProperty]
    private string _queueId = "main";

    [ObservableProperty]
    private string _category = "General";

    [ObservableProperty]
    private string _cookies = string.Empty;

    [ObservableProperty]
    private string _customHeadersRaw = string.Empty;

    [ObservableProperty]
    private AuthType _selectedAuthType = AuthType.None;

    [ObservableProperty]
    private string _username = string.Empty;

    [ObservableProperty]
    private string _passwordOrToken = string.Empty;

    [ObservableProperty]
    private ProxyType _selectedProxyType = ProxyType.None;

    [ObservableProperty]
    private string _proxyHost = string.Empty;

    [ObservableProperty]
    private int _proxyPort = 8080;

    [ObservableProperty]
    private string _expectedHashAlgo = "None";

    [ObservableProperty]
    private string _expectedHashValue = string.Empty;

    [ObservableProperty]
    private bool _autoStart = true;

    [ObservableProperty]
    private bool _sequentialMode;

    [ObservableProperty]
    private string _mirrorUrlsRaw = string.Empty;

    [ObservableProperty]
    private string? _validationError;

    public AddDownloadViewModel(
        IDownloadEngine engine,
        PortableSettings settings,
        ICategorizationService? categorizationService = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _categorizationService = categorizationService;
        _isAutoUpdatingDirectory = true;
        _saveDirectory = _settings.DefaultDownloadDirectory;
        _isAutoUpdatingDirectory = false;
        _maxConnections = _settings.DefaultMaxConnections;
    }

    partial void OnSaveDirectoryChanged(string value)
    {
        if (!_isAutoUpdatingDirectory)
        {
            _userEditedSaveDirectory = true;
        }
    }

    partial void OnUrlChanged(string value)
    {
        if (_categorizationService is null || string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("ftp", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("sftp", StringComparison.OrdinalIgnoreCase)))
        {
            _ = AutoCategorizeAsync(uri);
        }
    }

    internal async Task AutoCategorizeAsync(Uri uri)
    {
        if (_categorizationService is null)
        {
            return;
        }

        try
        {
            var rawFilename = Path.GetFileName(uri.LocalPath);
            if (string.IsNullOrWhiteSpace(rawFilename))
            {
                rawFilename = "download.bin";
            }

            var resolved = await _categorizationService
                .ResolveAsync(rawFilename, uri, _settings.DefaultDownloadDirectory)
                .ConfigureAwait(false);

            Category = resolved.CategoryName;
            if (!_userEditedSaveDirectory)
            {
                _isAutoUpdatingDirectory = true;
                try
                {
                    SaveDirectory = resolved.TargetDirectory;
                }
                finally
                {
                    _isAutoUpdatingDirectory = false;
                }
            }
        }
        catch
        {
            // Keep manual/default values if categorization lookup fails.
        }
    }

    public IReadOnlyList<AuthType> AuthTypes { get; } = Enum.GetValues<AuthType>();
    public IReadOnlyList<ProxyType> ProxyTypes { get; } = Enum.GetValues<ProxyType>();
    public IReadOnlyList<string> HashAlgorithms { get; } = ["None", "Sha256", "Sha1", "Md5"];
    public IReadOnlyList<string> Categories { get; } = ["General", "Video", "Audio", "Documents", "Archives", "Programs"];

    public event EventHandler<bool>? CloseRequested;

    [RelayCommand]
    private async Task ConfirmAsync()
    {
        ValidationError = null;

        if (!Uri.TryCreate(Url?.Trim(), UriKind.Absolute, out var uri) ||
            string.IsNullOrWhiteSpace(uri.Scheme))
        {
            ValidationError = "Please enter a valid absolute URL (http/https/ftp/sftp).";
            return;
        }

        var targetDir = string.IsNullOrWhiteSpace(SaveDirectory)
            ? _settings.DefaultDownloadDirectory
            : Path.GetFullPath(SaveDirectory.Trim());

        var headers = ParseHeaders(CustomHeadersRaw);
        AuthConfig? auth = SelectedAuthType != AuthType.None
            ? new AuthConfig(SelectedAuthType, Username, PasswordOrToken)
            : null;
        ProxyConfig? proxy = SelectedProxyType != ProxyType.None && !string.IsNullOrWhiteSpace(ProxyHost)
            ? new ProxyConfig(SelectedProxyType, ProxyHost.Trim(), ProxyPort, Username, PasswordOrToken)
            : null;

        HashAlgorithmType? hashAlgo = Enum.TryParse<HashAlgorithmType>(ExpectedHashAlgo, ignoreCase: true, out var parsedAlgo)
            ? parsedAlgo
            : null;

        var request = new DownloadRequest
        {
            Url = uri.AbsoluteUri,
            SaveDirectory = targetDir,
            Filename = string.IsNullOrWhiteSpace(Filename) ? null : Filename.Trim(),
            QueueId = string.IsNullOrWhiteSpace(QueueId) ? "main" : QueueId.Trim(),
            Category = string.IsNullOrWhiteSpace(Category) ? "General" : Category.Trim(),
            MaxConnections = Math.Clamp(MaxConnections, 1, 32),
            SpeedLimitBps = Math.Max(0, SpeedLimitKbps) * 1024L,
            Headers = headers,
            Cookies = string.IsNullOrWhiteSpace(Cookies) ? null : Cookies.Trim(),
            Auth = auth,
            Proxy = proxy,
            ExpectedHashAlgo = hashAlgo,
            ExpectedHashValue = string.IsNullOrWhiteSpace(ExpectedHashValue) ? null : ExpectedHashValue.Trim(),
            MirrorUrls = ParseMirrors(MirrorUrlsRaw),
            SequentialMode = SequentialMode,
            AutoStart = AutoStart
        };

        try
        {
            await _engine.EnqueueAsync(request);
            CloseRequested?.Invoke(this, true);
        }
        catch (Exception ex)
        {
            ValidationError = ex.Message;
        }
    }

    internal IReadOnlyDictionary<string, string>? GetParsedHeaders() => ParseHeaders(CustomHeadersRaw);

    internal ProxyConfig? GetParsedProxy() =>
        SelectedProxyType != ProxyType.None && !string.IsNullOrWhiteSpace(ProxyHost)
            ? new ProxyConfig(SelectedProxyType, ProxyHost.Trim(), ProxyPort, Username, PasswordOrToken)
            : null;

    private static List<string>? ParseMirrors(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var list = raw
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(static line => Uri.TryCreate(line, UriKind.Absolute, out var u) &&
                                  (u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                                   u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return list.Count > 0 ? list : null;
    }

    [RelayCommand]
    private void Cancel()
    {
        CloseRequested?.Invoke(this, false);
    }

    private static Dictionary<string, string>? ParseHeaders(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var lines = raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            var sep = line.IndexOf(':', StringComparison.Ordinal);
            if (sep <= 0)
            {
                continue;
            }

            var key = line[..sep].Trim();
            var value = line[(sep + 1)..].Trim();
            if (!string.IsNullOrEmpty(key))
            {
                dict[key] = value;
            }
        }

        return dict.Count > 0 ? dict : null;
    }
}
