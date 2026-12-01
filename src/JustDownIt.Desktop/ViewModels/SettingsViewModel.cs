using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject
{
    private readonly PortableSettings _settings;
    private readonly PortableSettingsStore _settingsStore;
    private readonly IBandwidthLimiter _bandwidthLimiter;
    private readonly ThemeManagerService _themeManager;
    private readonly IStartupRegistryService _startupRegistry;
    private readonly IClipboardMonitorService _clipboardMonitor;
    private readonly INativeMessagingInstaller? _nativeMessagingInstaller;
    private readonly IRemoteWebHostService? _remoteWebHost;

    [ObservableProperty]
    private string _defaultDownloadDirectory = string.Empty;

    [ObservableProperty]
    private int _defaultMaxConnections = 8;

    [ObservableProperty]
    private long _globalSpeedLimitKbps;

    [ObservableProperty]
    private string _selectedTheme = "Dark";

    [ObservableProperty]
    private string _accentColorHex = "#2563EB";

    [ObservableProperty]
    private bool _enableMiniWidget = true;

    [ObservableProperty]
    private bool _enableDropZone;

    [ObservableProperty]
    private bool _enableClipboardMonitor = true;

    [ObservableProperty]
    private bool _enableToastNotifications = true;

    [ObservableProperty]
    private bool _minimizeToTrayOnClose = true;

    [ObservableProperty]
    private bool _startWithWindows;

    [ObservableProperty]
    private bool _autoExtractArchives;

    [ObservableProperty]
    private bool _scanWithWindowsDefender;

    [ObservableProperty]
    private string _autoMoveCompletedDirectory = string.Empty;

    [ObservableProperty]
    private string _browserExtensionId = string.Empty;

    [ObservableProperty]
    private string? _browserIntegrationStatus;

    [ObservableProperty]
    private bool _remoteWebApiEnabled;

    [ObservableProperty]
    private int _remoteWebApiPort = 17890;

    [ObservableProperty]
    private string _remoteWebApiKey = string.Empty;

    [ObservableProperty]
    private string? _remoteWebApiStatus;

    public SettingsViewModel(
        PortableSettings settings,
        PortableSettingsStore settingsStore,
        IBandwidthLimiter bandwidthLimiter,
        ThemeManagerService themeManager,
        IStartupRegistryService startupRegistry,
        IClipboardMonitorService clipboardMonitor,
        INativeMessagingInstaller? nativeMessagingInstaller = null,
        IRemoteWebHostService? remoteWebHost = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _bandwidthLimiter = bandwidthLimiter ?? throw new ArgumentNullException(nameof(bandwidthLimiter));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _startupRegistry = startupRegistry ?? throw new ArgumentNullException(nameof(startupRegistry));
        _clipboardMonitor = clipboardMonitor ?? throw new ArgumentNullException(nameof(clipboardMonitor));
        _nativeMessagingInstaller = nativeMessagingInstaller;
        _remoteWebHost = remoteWebHost;

        LoadFromSettings();
    }

    public IReadOnlyList<string> AvailableThemes { get; } = ["Dark", "Light"];

    public event EventHandler<bool>? CloseRequested;

    public void LoadFromSettings()
    {
        DefaultDownloadDirectory = _settings.DefaultDownloadDirectory;
        DefaultMaxConnections = _settings.DefaultMaxConnections;
        GlobalSpeedLimitKbps = _settings.GlobalSpeedLimitBps / 1024L;
        SelectedTheme = _settings.Theme;
        AccentColorHex = _settings.AccentColorHex;
        EnableMiniWidget = _settings.EnableMiniWidget;
        EnableDropZone = _settings.EnableDropZone;
        EnableClipboardMonitor = _settings.EnableClipboardMonitor;
        EnableToastNotifications = _settings.EnableToastNotifications;
        MinimizeToTrayOnClose = _settings.MinimizeToTrayOnClose;
        StartWithWindows = _settings.StartWithWindows;
        AutoExtractArchives = _settings.AutoExtractArchives;
        ScanWithWindowsDefender = _settings.ScanWithWindowsDefender;
        AutoMoveCompletedDirectory = _settings.AutoMoveCompletedDirectory ?? string.Empty;
        RemoteWebApiEnabled = _settings.RemoteWebApiEnabled;
        RemoteWebApiPort = _settings.RemoteWebApiPort;
        RemoteWebApiKey = string.IsNullOrWhiteSpace(_settings.RemoteWebApiKey)
            ? (_remoteWebHost?.GenerateApiKey() ?? string.Empty)
            : _settings.RemoteWebApiKey;
        RemoteWebApiStatus = _remoteWebHost?.IsRunning == true
            ? $"Running on {_remoteWebHost.ListeningUrl}"
            : "Stopped (Disabled by default)";
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var previousStartup = _settings.StartWithWindows;

        _settings.DefaultDownloadDirectory = string.IsNullOrWhiteSpace(DefaultDownloadDirectory)
            ? _settings.DefaultDownloadDirectory
            : DefaultDownloadDirectory.Trim();
        _settings.DefaultMaxConnections = Math.Clamp(DefaultMaxConnections, 1, 32);
        _settings.GlobalSpeedLimitBps = Math.Max(0, GlobalSpeedLimitKbps) * 1024L;
        _settings.Theme = SelectedTheme;
        _settings.AccentColorHex = string.IsNullOrWhiteSpace(AccentColorHex) ? "#2563EB" : AccentColorHex.Trim();
        _settings.EnableMiniWidget = EnableMiniWidget;
        _settings.EnableDropZone = EnableDropZone;
        _settings.EnableClipboardMonitor = EnableClipboardMonitor;
        _settings.EnableToastNotifications = EnableToastNotifications;
        _settings.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        _settings.StartWithWindows = StartWithWindows;
        _settings.AutoExtractArchives = AutoExtractArchives;
        _settings.ScanWithWindowsDefender = ScanWithWindowsDefender;
        _settings.AutoMoveCompletedDirectory = string.IsNullOrWhiteSpace(AutoMoveCompletedDirectory)
            ? null
            : AutoMoveCompletedDirectory.Trim();
        _settings.RemoteWebApiEnabled = RemoteWebApiEnabled;
        _settings.RemoteWebApiPort = Math.Clamp(RemoteWebApiPort, 1024, 65535);
        _settings.RemoteWebApiKey = string.IsNullOrWhiteSpace(RemoteWebApiKey)
            ? (_remoteWebHost?.GenerateApiKey() ?? string.Empty)
            : RemoteWebApiKey.Trim();

        if (_remoteWebHost is not null)
        {
            if (_settings.RemoteWebApiEnabled)
            {
                await _remoteWebHost.StartAsync(
                    _settings.RemoteWebApiBindAddress,
                    _settings.RemoteWebApiPort,
                    _settings.RemoteWebApiKey).ConfigureAwait(false);
                RemoteWebApiStatus = $"Running on {_remoteWebHost.ListeningUrl}";
            }
            else if (_remoteWebHost.IsRunning)
            {
                await _remoteWebHost.StopAsync().ConfigureAwait(false);
                RemoteWebApiStatus = "Stopped";
            }
        }

        _bandwidthLimiter.GlobalLimitBytesPerSecond = _settings.GlobalSpeedLimitBps;
        _themeManager.ApplyTheme(_settings.Theme, _settings.AccentColorHex);

        if (EnableClipboardMonitor)
        {
            _clipboardMonitor.Start();
        }
        else
        {
            _clipboardMonitor.Stop();
        }

        if (previousStartup != StartWithWindows)
        {
            var exePath = Environment.ProcessPath ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                _startupRegistry.SetEnabled(StartWithWindows, exePath);
            }
        }

        await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
        CloseRequested?.Invoke(this, true);
    }

    [RelayCommand]
    private void InstallBrowserIntegration()
    {
        if (_nativeMessagingInstaller is null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(BrowserExtensionId))
        {
            BrowserIntegrationStatus = "Enter the unpacked Chromium Extension ID first.";
            return;
        }

        var keys = _nativeMessagingInstaller.InstallAll(BrowserExtensionId.Trim());
        BrowserIntegrationStatus = $"Registered NativeHost for {keys.Count} browser(s) (Chrome/Edge/Brave/Firefox).";
    }

    [RelayCommand]
    private void UninstallBrowserIntegration()
    {
        _nativeMessagingInstaller?.UninstallAll();
        BrowserIntegrationStatus = "Removed browser Native Messaging host entries.";
    }

    [RelayCommand]
    private void GenerateApiKey()
    {
        RemoteWebApiKey = _remoteWebHost?.GenerateApiKey() ?? Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
    }

    [RelayCommand]
    private void Cancel()
    {
        CloseRequested?.Invoke(this, false);
    }
}
