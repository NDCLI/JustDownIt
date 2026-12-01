using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Interop;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class UiAppearanceAndLocalizationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _previousLanguage;

    public UiAppearanceAndLocalizationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_UiLocTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _previousLanguage = LocalizationManager.Instance.CurrentLanguageCode;
    }

    public void Dispose()
    {
        LocalizationManager.Instance.SetLanguage(_previousLanguage);
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public void LocalizationManager_HasCompleteEnViKeyParity_AndSwitchesLiveWithoutRestart()
    {
        var enKeys = LocalizationManager.EnglishStrings.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();
        var viKeys = LocalizationManager.VietnameseStrings.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToList();

        Assert.Equal(enKeys, viKeys);
        Assert.DoesNotContain(LocalizationManager.EnglishStrings.Values, string.IsNullOrWhiteSpace);
        Assert.DoesNotContain(LocalizationManager.VietnameseStrings.Values, string.IsNullOrWhiteSpace);

        Assert.Equal("vi", LocalizationManager.ResolveEffectiveLanguage("vi", CultureInfo.GetCultureInfo("en-US")));
        Assert.Equal("en", LocalizationManager.ResolveEffectiveLanguage("en", CultureInfo.GetCultureInfo("vi-VN")));
        Assert.Equal("vi", LocalizationManager.ResolveEffectiveLanguage("system", CultureInfo.GetCultureInfo("vi-VN")));
        Assert.Equal("en", LocalizationManager.ResolveEffectiveLanguage("system", CultureInfo.GetCultureInfo("en-US")));

        var mgr = LocalizationManager.Instance;
        var indexerChanged = false;
        void Handler(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == "Item[]")
            {
                indexerChanged = true;
            }
        }

        mgr.PropertyChanged += Handler;
        try
        {
            mgr.SetLanguage("en");
            Assert.Equal("Add URL", mgr["Nav_AddUrl"]);
            Assert.Equal("Appearance & Language", mgr["Settings_Tab_Appearance"]);

            indexerChanged = false;
            mgr.SetLanguage("vi");
            Assert.True(indexerChanged);
            Assert.Equal("vi", mgr.EffectiveLanguage);
            Assert.Equal("Thêm URL", mgr["Nav_AddUrl"]);
            Assert.Equal("Giao diện & Ngôn ngữ", mgr["Settings_Tab_Appearance"]);
        }
        finally
        {
            mgr.PropertyChanged -= Handler;
        }
    }

    [Fact]
    public void AppearancePaletteBuilder_AccentTintCardOpacityAndWindowOpacity_WorkAccurately()
    {
        var red = AppearancePaletteBuilder.Build(true, "#C50F1F", 1.0, "None", 1.0, 0.20);
        var blue = AppearancePaletteBuilder.Build(true, "#0078D4", 1.0, "None", 1.0, 0.20);
        Assert.NotEqual(red.Card, blue.Card);
        Assert.True(red.Card.R > blue.Card.R);
        Assert.True(blue.Card.B > red.Card.B);

        var cardScaled = AppearancePaletteBuilder.Build(true, "#2563EB", 1.0, "None", 0.60, 0.08);
        Assert.InRange(cardScaled.Card.A, (byte)152, (byte)154);

        var windowScaled = AppearancePaletteBuilder.Build(true, "#2563EB", 0.50, "None", 1.0, 0.08);
        Assert.InRange(windowScaled.WindowSurface.A, (byte)126, (byte)129);

        var micaSolid = AppearancePaletteBuilder.Build(true, "#2563EB", 1.00, "Mica", 1.0, 0.08);
        Assert.Equal(255, micaSolid.WindowSurface.A);
        Assert.Equal(255, micaSolid.Panel.A);

        var zeroTint = AppearancePaletteBuilder.Build(true, "#C50F1F", 1.0, "None", 1.0, 0.00);
        Assert.Equal(0x2A, zeroTint.Card.R);
        Assert.Equal(0x2D, zeroTint.Card.G);
        Assert.Equal(0x35, zeroTint.Card.B);
    }

    [Fact]
    public void ThemeManagerService_ResolvesThemeDensityTypographyAndWin10BackdropFallback()
    {
        Assert.False(ThemeManagerService.ResolveIsDark("Light"));
        Assert.True(ThemeManagerService.ResolveIsDark("Dark"));
        Assert.True(ThemeManagerService.ResolveIsDark("System", () => true));
        Assert.False(ThemeManagerService.ResolveIsDark("System", () => false));

        Assert.Equal(0.92, ThemeManagerService.GetFontScale("Small"));
        Assert.Equal(1.0, ThemeManagerService.GetFontScale("Normal"));
        Assert.Equal(1.12, ThemeManagerService.GetFontScale("Large"));

        Assert.Equal(34.0, ThemeManagerService.GetRowHeight("Compact"));
        Assert.Equal(44.0, ThemeManagerService.GetRowHeight("Comfortable"));
        Assert.Equal(54.0, ThemeManagerService.GetRowHeight("Spacious"));

        Assert.Equal("None", ThemeManagerService.GetEffectiveBackdropMode("Mica", isWindows11: false));
        Assert.Equal("None", ThemeManagerService.GetEffectiveBackdropMode("Acrylic", isWindows11: false));
        Assert.Equal("Mica", ThemeManagerService.GetEffectiveBackdropMode("Auto", isWindows11: true));
        Assert.Equal("Acrylic", ThemeManagerService.GetEffectiveBackdropMode("Acrylic", isWindows11: true));

        using var themeManager = new ThemeManagerService();
        themeManager.ApplyAppearance(new PortableSettings
        {
            Theme = "Light",
            AccentColorHex = "#107C10",
            WindowBackdrop = "Acrylic",
            UiDensity = "Compact",
            TextSize = "Large",
            BaseFontSize = 16.0,
            CardCornerRadius = 14.0,
            WindowOpacity = 0.70
        });

        Assert.False(themeManager.IsDarkTheme);
        Assert.NotEmpty(ThemeManagerService.AccentPresets);
    }

    [Fact]
    public void AppFluentWindow_And_WindowTransparencyHelper_EnablePerPixelTransparencyAndRestoreOpaque()
    {
        Exception? threadEx = null;
        var allowsTransparency = false;
        var winStyle = WindowStyle.SingleBorderWindow;
        var usesPerPixel = false;
        Color compBg = default;
        byte opaqueAlpha = 0;
        byte blurSurfaceAlpha = 0;
        byte noneSurfaceAlpha = 0;
        byte restoredAlpha = 0;
        Thickness glass = new(-99);

        var sta = new Thread(() =>
        {
            try
            {
                var window = new AppFluentWindow
                {
                    Width = 480,
                    Height = 320,
                    Left = 100,
                    Top = 100,
                    ShowInTaskbar = false,
                    ShowActivated = false
                };

                var grid = new System.Windows.Controls.Grid();
                window.Content = grid;
                window.Show();

                allowsTransparency = window.AllowsTransparency;
                winStyle = window.WindowStyle;

                var frame = new System.Windows.Threading.DispatcherFrame();
                _ = System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                    System.Windows.Threading.DispatcherPriority.ApplicationIdle,
                    new Action(() => frame.Continue = false));
                System.Windows.Threading.Dispatcher.PushFrame(frame);

                var solidPalette = AppearancePaletteBuilder.Build(true, "#2563EB", 1.00, "Blur", 1.0, 0.08);
                _ = WindowTransparencyHelper.Apply(window, solidPalette, "Blur", isDarkMode: true, forceOpaque: true);
                opaqueAlpha = ((SolidColorBrush)window.Background).Color.A;

                var blurPalette = AppearancePaletteBuilder.Build(true, "#C50F1F", 0.40, "Blur", 1.0, 0.25);
                _ = WindowTransparencyHelper.Apply(window, blurPalette, "Blur", isDarkMode: true);
                blurSurfaceAlpha = ((SolidColorBrush)window.Background).Color.A;

                var hwnd = new WindowInteropHelper(window).Handle;
                var hs = HwndSource.FromHwnd(hwnd);
                if (hs?.CompositionTarget is not null)
                {
                    compBg = hs.CompositionTarget.BackgroundColor;
                    usesPerPixel = hs.CompositionTarget.UsesPerPixelOpacity;
                }

                glass = WindowChrome.GetWindowChrome(window)?.GlassFrameThickness ?? new Thickness(-99);

                var nonePalette = AppearancePaletteBuilder.Build(true, "#C50F1F", 0.40, "None", 1.0, 0.25);
                _ = WindowTransparencyHelper.Apply(window, nonePalette, "None", isDarkMode: true);
                noneSurfaceAlpha = ((SolidColorBrush)window.Background).Color.A;

                _ = WindowTransparencyHelper.Apply(window, solidPalette, "None", isDarkMode: true, forceOpaque: true);
                restoredAlpha = ((SolidColorBrush)window.Background).Color.A;

                window.Close();
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        Assert.Null(threadEx);
        Assert.True(allowsTransparency);
        Assert.Equal(WindowStyle.None, winStyle);
        Assert.True(usesPerPixel);
        Assert.Equal(Colors.Transparent, compBg);
        Assert.Equal(new Thickness(0), glass);
        Assert.Equal(255, opaqueAlpha);
        Assert.InRange(blurSurfaceAlpha, (byte)101, (byte)103);
        Assert.InRange(noneSurfaceAlpha, (byte)101, (byte)103);
        Assert.Equal(255, restoredAlpha);
    }

    [Fact]
    public async Task SettingsViewModel_PreviewsAppearanceAndLanguageLive_RevertsOnCancel_AndPersistsOnSave()
    {
        var configPath = Path.Combine(_tempDir, "config.json");
        var store = new PortableSettingsStore(configPath);
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            Language = "en",
            Theme = "Dark",
            AccentColorHex = "#2563EB",
            WindowBackdrop = "None",
            UiDensity = "Comfortable",
            TextSize = "Normal",
            BaseFontSize = 13.5,
            CardMaxWidth = 980,
            CardCornerRadius = 10,
            CardPadding = 14,
            SidebarWidth = 236,
            WindowOpacity = 1.0,
            CardOpacity = 1.0,
            CardTintStrength = 0.08
        };

        LocalizationManager.Instance.SetLanguage("en");
        using var themeManager = new ThemeManagerService();
        themeManager.ApplyAppearance(settings);
        using var clipboard = new StubClipboard();
        using var vm = new SettingsViewModel(
            settings,
            store,
            new TokenBucketBandwidthLimiter(),
            themeManager,
            new StubStartup(),
            clipboard,
            localizationService: LocalizationManager.Instance);

        // Live preview updates (language, theme, preset accent, sliders, transparency) without Save
        vm.SelectedLanguage = "vi";
        vm.SelectedTheme = "Light";
        vm.SelectAccentPresetCommand.Execute("#107C10");
        vm.BaseFontSize = 16.0;
        vm.SetWindowTransparencyPresetCommand.Execute("30");
        vm.CardTransparencyPercent = 25;
        vm.CardTintStrength = 0.22;

        Assert.Equal("vi", LocalizationManager.Instance.EffectiveLanguage);
        Assert.False(themeManager.IsDarkTheme);
        Assert.Equal("#107C10", vm.AccentColorHex);
        Assert.Equal(0.70, vm.WindowOpacity);
        Assert.Equal(70, vm.WindowOpacityPercent);
        Assert.Equal(0.75, vm.CardOpacity);
        Assert.False(vm.UseSystemAccent);

        // Cancel reverts back to original persisted settings
        vm.CancelCommand.Execute(null);
        Assert.Equal("en", LocalizationManager.Instance.EffectiveLanguage);
        Assert.True(themeManager.IsDarkTheme);

        // Change again, test explicit % input + Save -> persists all EzCompany fields cleanly to config.json
        vm.SelectedLanguage = "vi";
        vm.SelectedTheme = "Light";
        vm.UseSystemAccent = true;
        vm.SelectAccentPresetCommand.Execute("#744DA9");
        vm.SelectedBackdrop = "Acrylic";
        vm.SelectedDensity = "Compact";
        vm.BaseFontSize = 15.5;
        vm.CardMaxWidth = 1120;
        vm.CardCornerRadius = 14;
        vm.CardPadding = 20;
        vm.SidebarWidth = 280;
        vm.WindowTransparencyInput = "40";
        vm.ApplyWindowTransparencyInputCommand.Execute(null);
        vm.CardTransparencyPercent = 20;
        vm.CardTintStrength = 0.16;
        vm.EnableAnimations = false;
        vm.ShowSpeedGraphInInspector = false;

        await vm.SaveCommand.ExecuteAsync(null);

        var reloaded = await store.LoadAsync();
        Assert.Equal("vi", reloaded.Language);
        Assert.Equal("Light", reloaded.Theme);
        Assert.Equal("#744DA9", reloaded.AccentColorHex);
        Assert.Equal("Acrylic", reloaded.WindowBackdrop);
        Assert.Equal("Compact", reloaded.UiDensity);
        Assert.Equal(15.5, reloaded.BaseFontSize);
        Assert.Equal(1120, reloaded.CardMaxWidth);
        Assert.Equal(14, reloaded.CardCornerRadius);
        Assert.Equal(20, reloaded.CardPadding);
        Assert.Equal(280, reloaded.SidebarWidth);
        Assert.Equal(0.60, reloaded.WindowOpacity);
        Assert.Equal(0.80, reloaded.CardOpacity);
        Assert.Equal(0.16, reloaded.CardTintStrength);
        Assert.False(reloaded.EnableAnimations);
        Assert.False(reloaded.ShowSpeedGraphInInspector);
    }

    [Fact]
    public void MiniWidgetViewModel_SupportsHideToTrayAndFullAppExitCommands()
    {
        var navigator = new TrackingNavigator();
        var miniVm = new MiniWidgetViewModel(new StubEngine(), navigator);
        miniVm.IsFlyoutOpen = true;

        miniVm.HideToTrayCommand.Execute(null);
        Assert.False(miniVm.IsFlyoutOpen);
        Assert.Equal(false, navigator.LastMiniWidgetVisible);
        Assert.False(navigator.ExitRequested);

        miniVm.IsFlyoutOpen = true;
        miniVm.ExitApplicationCommand.Execute(null);
        Assert.False(miniVm.IsFlyoutOpen);
        Assert.True(navigator.ExitRequested);
    }

    [Fact]
    public void TrayIconService_RegistersNativeTrayIconBuildsLocalizedMenuAndDisposesCleanly()
    {
        Exception? threadEx = null;
        var recordedMessages = new System.Collections.Generic.List<uint>();
        uint? recordedStructSize = null;
        var registeredAfterInit = false;
        var registeredAfterDispose = true;
        var exitFired = false;
        var itemCount = 0;
        string? firstHeader = null;

        var sta = new Thread(() =>
        {
            try
            {
                var trayLoc = new IsolatedTrayLocalization();

                // 1. Exercise real Win32 HwndSource + Shell_NotifyIconW safely (works even when Shell_TrayWnd is absent in headless sandbox).
                using (var realTray = new TrayIconService(NullLogger<TrayIconService>.Instance, trayLoc))
                {
                    realTray.Initialize();
                    realTray.UpdateTooltip("JustDownIt — 1 · 1.5 MB/s");
                }

                // 2. Verify full NIM_ADD -> NIM_MODIFY -> Menu -> NIM_DELETE lifecycle & struct cbSize deterministically.
                using var tray = new TrayIconService(
                    NullLogger<TrayIconService>.Instance,
                    trayLoc,
                    (msg, hwnd, cbSize) =>
                    {
                        recordedMessages.Add(msg);
                        recordedStructSize = cbSize;
                        return hwnd != nint.Zero;
                    });
                tray.ExitRequested += (_, _) => exitFired = true;
                tray.Initialize();
                registeredAfterInit = tray.IsRegistered;
                tray.UpdateTooltip("JustDownIt — 2 · 4.2 MB/s");
                trayLoc.SetLanguage("en");

                var menu = tray.BuildContextMenu();
                itemCount = menu.Items.Count;
                if (menu.Items[0] is System.Windows.Controls.MenuItem openMenuItem)
                {
                    firstHeader = openMenuItem.Header?.ToString();
                }

                if (menu.Items[^1] is System.Windows.Controls.MenuItem exitMenuItem)
                {
                    exitMenuItem.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.MenuItem.ClickEvent));
                }

                tray.Dispose();
                registeredAfterDispose = tray.IsRegistered;
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        sta.Join();

        Assert.Null(threadEx);
        Assert.True(registeredAfterInit);
        Assert.False(registeredAfterDispose);
        Assert.Equal(nint.Size == 8 ? 976u : 956u, recordedStructSize);
        Assert.Equal([0u, 1u, 1u, 2u], recordedMessages);
        Assert.Equal("Open JustDownIt", firstHeader);
        Assert.Equal(8, itemCount);
        Assert.True(exitFired);
    }

    private sealed class StubClipboard : IClipboardMonitorService
    {
        public bool IsMonitoring => false;
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class StubStartup : IStartupRegistryService
    {
        public bool IsEnabled() => false;
        public void SetEnabled(bool enable, string executablePath) { }
    }

    private sealed class StubEngine : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public Task InitializeAsync(System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, System.Threading.CancellationToken ct = default) => Task.FromResult(new DownloadItem());
        public Task StartAsync(string downloadId, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string downloadId, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, System.Collections.Generic.IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, System.Threading.CancellationToken ct = default) => Task.CompletedTask;
        public System.Collections.Generic.IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class TrackingNavigator : IWindowNavigator
    {
        public bool? LastMiniWidgetVisible { get; private set; }
        public bool ExitRequested { get; private set; }
        public void ShowMainWindow() { }
        public void ShowAddDownloadDialog(string? prefilledUrl = null) { }
        public void ShowMediaDownloadDialog(string? prefilledUrl = null) { }
        public void ShowTorrentSelectionDialog(string? prefilledSource = null) { }
        public void ShowBatchDownloadDialog() { }
        public void ShowQueueManagerWindow() { }
        public void ShowCategoryRulesWindow() { }
        public void ShowPowerCountdownDialog(PostCompletionAction action) { }
        public void ShowSettingsWindow() { }
        public void ShowTaskDetailsWindow(string downloadId) { }
        public void ShowBrowserDownloadPopup(JustDownIt.Desktop.Services.BrowserDownloadInterceptedEventArgs args) { }
        public void SetMiniWidgetVisible(bool visible) => LastMiniWidgetVisible = visible;
        public void SetDropZoneVisible(bool visible) { }
        public void CloseAuxiliaryWindows() { }
        public void RequestExitApplication() => ExitRequested = true;
        public void OpenFile(string filePath) { }
        public void OpenContainingFolder(string filePath) { }
    }

    private sealed class IsolatedTrayLocalization : ILocalizationService
    {
        public string CurrentLanguageCode { get; private set; } = "vi";
        public string EffectiveLanguage => CurrentLanguageCode;
        public CultureInfo Culture => CultureInfo.GetCultureInfo(EffectiveLanguage == "vi" ? "vi-VN" : "en-US");
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public event EventHandler? LanguageChanged;
        public string this[string key] => Get(key);
        public string Get(string key)
        {
            var dict = EffectiveLanguage == "vi" ? LocalizationManager.VietnameseStrings : LocalizationManager.EnglishStrings;
            return dict.TryGetValue(key, out var val) ? val : key;
        }
        public string Format(string key, params object[] args) => string.Format(Culture, Get(key), args);
        public void SetLanguage(string? languageCode)
        {
            var next = string.Equals(languageCode, "vi", StringComparison.OrdinalIgnoreCase) ? "vi" : "en";
            if (!string.Equals(CurrentLanguageCode, next, StringComparison.Ordinal))
            {
                CurrentLanguageCode = next;
                LanguageChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
