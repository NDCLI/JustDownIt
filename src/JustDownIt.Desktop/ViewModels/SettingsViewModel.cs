using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly PortableSettings _settings;
    private readonly PortableSettingsStore _settingsStore;
    private readonly IBandwidthLimiter _bandwidthLimiter;
    private readonly ThemeManagerService _themeManager;
    private readonly IStartupRegistryService _startupRegistry;
    private readonly IClipboardMonitorService _clipboardMonitor;
    private readonly INativeMessagingInstaller? _nativeMessagingInstaller;
    private readonly IRemoteWebHostService? _remoteWebHost;
    private readonly ILocalizationService _localization;
    private bool _isLoading;
    private int _disposed;

    [ObservableProperty]
    private int _selectedTabIndex = 1;

    [ObservableProperty]
    private string _defaultDownloadDirectory = string.Empty;

    [ObservableProperty]
    private int _defaultMaxConnections = 8;

    [ObservableProperty]
    private long _globalSpeedLimitKbps;

    [ObservableProperty]
    private string _selectedLanguage = "system";

    [ObservableProperty]
    private string _selectedTheme = "Dark";

    [ObservableProperty]
    private string _accentColorHex = "#2563EB";

    [ObservableProperty]
    private bool _useSystemAccent;

    [ObservableProperty]
    private string _selectedBackdrop = "Auto";

    [ObservableProperty]
    private string _selectedDensity = "Comfortable";

    [ObservableProperty]
    private string _selectedTextSize = "Normal";

    [ObservableProperty]
    private bool _enableAnimations = true;

    [ObservableProperty]
    private bool _showSpeedGraphInInspector = true;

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
        IRemoteWebHostService? remoteWebHost = null,
        ILocalizationService? localizationService = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settingsStore = settingsStore ?? throw new ArgumentNullException(nameof(settingsStore));
        _bandwidthLimiter = bandwidthLimiter ?? throw new ArgumentNullException(nameof(bandwidthLimiter));
        _themeManager = themeManager ?? throw new ArgumentNullException(nameof(themeManager));
        _startupRegistry = startupRegistry ?? throw new ArgumentNullException(nameof(startupRegistry));
        _clipboardMonitor = clipboardMonitor ?? throw new ArgumentNullException(nameof(clipboardMonitor));
        _nativeMessagingInstaller = nativeMessagingInstaller;
        _remoteWebHost = remoteWebHost;
        _localization = localizationService ?? LocalizationManager.Instance;

        LanguageOptions =
        [
            new("system", "Settings_Lang_System", _localization.Get("Settings_Lang_System")),
            new("en", "Settings_Lang_En", _localization.Get("Settings_Lang_En")),
            new("vi", "Settings_Lang_Vi", _localization.Get("Settings_Lang_Vi"))
        ];

        ThemeOptions =
        [
            new("System", "Settings_Theme_System", _localization.Get("Settings_Theme_System")),
            new("Dark", "Settings_Theme_Dark", _localization.Get("Settings_Theme_Dark")),
            new("Light", "Settings_Theme_Light", _localization.Get("Settings_Theme_Light"))
        ];

        BackdropOptions =
        [
            new("Auto", "Settings_Backdrop_Auto", _localization.Get("Settings_Backdrop_Auto")),
            new("Mica", "Settings_Backdrop_Mica", _localization.Get("Settings_Backdrop_Mica")),
            new("Acrylic", "Settings_Backdrop_Acrylic", _localization.Get("Settings_Backdrop_Acrylic")),
            new("None", "Settings_Backdrop_None", _localization.Get("Settings_Backdrop_None"))
        ];

        DensityOptions =
        [
            new("Compact", "Settings_Density_Compact", _localization.Get("Settings_Density_Compact")),
            new("Comfortable", "Settings_Density_Comfortable", _localization.Get("Settings_Density_Comfortable")),
            new("Spacious", "Settings_Density_Spacious", _localization.Get("Settings_Density_Spacious"))
        ];

        TextSizeOptions =
        [
            new("Small", "Settings_TextSize_Small", _localization.Get("Settings_TextSize_Small")),
            new("Normal", "Settings_TextSize_Normal", _localization.Get("Settings_TextSize_Normal")),
            new("Large", "Settings_TextSize_Large", _localization.Get("Settings_TextSize_Large"))
        ];

        _localization.LanguageChanged += OnLanguageChanged;
        LoadFromSettings();
    }

    public bool IsWindows11 => Win32WindowHelper.IsWindows11;
    public IReadOnlyList<string> AvailableThemes { get; } = ["System", "Dark", "Light"];
    public IReadOnlyList<AccentPreset> AccentPresets => ThemeManagerService.AccentPresets;
    public ObservableCollection<LocalizedOptionItem> LanguageOptions { get; }
    public ObservableCollection<LocalizedOptionItem> ThemeOptions { get; }
    public ObservableCollection<LocalizedOptionItem> BackdropOptions { get; }
    public ObservableCollection<LocalizedOptionItem> DensityOptions { get; }
    public ObservableCollection<LocalizedOptionItem> TextSizeOptions { get; }

    public event EventHandler<bool>? CloseRequested;

    public void LoadFromSettings()
    {
        _isLoading = true;
        try
        {
            DefaultDownloadDirectory = _settings.DefaultDownloadDirectory;
            DefaultMaxConnections = _settings.DefaultMaxConnections;
            GlobalSpeedLimitKbps = _settings.GlobalSpeedLimitBps / 1024L;

            SelectedLanguage = LocalizationManager.NormalizeCode(_settings.Language);
            SelectedTheme = NormalizeTheme(_settings.Theme);
            AccentColorHex = string.IsNullOrWhiteSpace(_settings.AccentColorHex) ? "#2563EB" : _settings.AccentColorHex;
            UseSystemAccent = _settings.UseSystemAccent;
            SelectedBackdrop = string.IsNullOrWhiteSpace(_settings.WindowBackdrop) ? "Auto" : _settings.WindowBackdrop;
            SelectedDensity = string.IsNullOrWhiteSpace(_settings.UiDensity) ? "Comfortable" : _settings.UiDensity;
            SelectedTextSize = string.IsNullOrWhiteSpace(_settings.TextSize) ? "Normal" : _settings.TextSize;
            EnableAnimations = _settings.EnableAnimations;
            ShowSpeedGraphInInspector = _settings.ShowSpeedGraphInInspector;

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
        finally
        {
            _isLoading = false;
        }
    }

    partial void OnSelectedLanguageChanged(string value)
    {
        if (!_isLoading)
        {
            _localization.SetLanguage(value);
        }
    }

    partial void OnSelectedThemeChanged(string value) => PreviewAppearanceIfReady();
    partial void OnAccentColorHexChanged(string value) => PreviewAppearanceIfReady();
    partial void OnUseSystemAccentChanged(bool value) => PreviewAppearanceIfReady();
    partial void OnSelectedBackdropChanged(string value) => PreviewAppearanceIfReady();
    partial void OnSelectedDensityChanged(string value) => PreviewAppearanceIfReady();
    partial void OnSelectedTextSizeChanged(string value) => PreviewAppearanceIfReady();

    private void PreviewAppearanceIfReady()
    {
        if (_isLoading)
        {
            return;
        }

        _themeManager.ApplyAppearance(new PortableSettings
        {
            Theme = SelectedTheme,
            AccentColorHex = string.IsNullOrWhiteSpace(AccentColorHex) ? "#2563EB" : AccentColorHex.Trim(),
            UseSystemAccent = UseSystemAccent,
            WindowBackdrop = SelectedBackdrop,
            UiDensity = SelectedDensity,
            TextSize = SelectedTextSize,
            EnableAnimations = EnableAnimations,
            ShowSpeedGraphInInspector = ShowSpeedGraphInInspector
        });
    }

    public void RevertPreview()
    {
        _localization.SetLanguage(_settings.Language);
        _themeManager.ApplyAppearance(_settings);
    }

    [RelayCommand]
    private void SelectAccentPreset(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
        {
            return;
        }

        UseSystemAccent = false;
        AccentColorHex = hex;
    }

    [RelayCommand]
    private void ResetAppearanceDefaults()
    {
        SelectedLanguage = "system";
        SelectedTheme = "Dark";
        AccentColorHex = "#2563EB";
        UseSystemAccent = false;
        SelectedBackdrop = "Auto";
        SelectedDensity = "Comfortable";
        SelectedTextSize = "Normal";
        EnableAnimations = true;
        ShowSpeedGraphInInspector = true;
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

        _settings.Language = LocalizationManager.NormalizeCode(SelectedLanguage);
        _settings.Theme = NormalizeTheme(SelectedTheme);
        _settings.AccentColorHex = string.IsNullOrWhiteSpace(AccentColorHex) ? "#2563EB" : AccentColorHex.Trim();
        _settings.UseSystemAccent = UseSystemAccent;
        _settings.WindowBackdrop = string.IsNullOrWhiteSpace(SelectedBackdrop) ? "Auto" : SelectedBackdrop;
        _settings.UiDensity = string.IsNullOrWhiteSpace(SelectedDensity) ? "Comfortable" : SelectedDensity;
        _settings.TextSize = string.IsNullOrWhiteSpace(SelectedTextSize) ? "Normal" : SelectedTextSize;
        _settings.EnableAnimations = EnableAnimations;
        _settings.ShowSpeedGraphInInspector = ShowSpeedGraphInInspector;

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
        _localization.SetLanguage(_settings.Language);
        _themeManager.ApplyAppearance(_settings);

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
        RevertPreview();
        CloseRequested?.Invoke(this, false);
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        RefreshOptionLabels(LanguageOptions);
        RefreshOptionLabels(ThemeOptions);
        RefreshOptionLabels(BackdropOptions);
        RefreshOptionLabels(DensityOptions);
        RefreshOptionLabels(TextSizeOptions);
    }

    private void RefreshOptionLabels(ObservableCollection<LocalizedOptionItem> items)
    {
        foreach (var item in items)
        {
            item.Label = _localization.Get(item.LabelKey);
        }
    }

    private static string NormalizeTheme(string? theme)
    {
        if (string.Equals(theme, "Light", StringComparison.OrdinalIgnoreCase))
        {
            return "Light";
        }

        if (string.Equals(theme, "System", StringComparison.OrdinalIgnoreCase))
        {
            return "System";
        }

        return "Dark";
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _localization.LanguageChanged -= OnLanguageChanged;
        }
    }
}
