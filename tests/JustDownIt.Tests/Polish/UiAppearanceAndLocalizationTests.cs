using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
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
            AccentColorHex = "#10B981",
            WindowBackdrop = "Acrylic",
            UiDensity = "Compact",
            TextSize = "Large"
        });

        Assert.False(themeManager.IsDarkTheme);
        Assert.NotEmpty(ThemeManagerService.AccentPresets);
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
            UiDensity = "Comfortable",
            TextSize = "Normal"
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

        // Live preview updates without Save yet
        vm.SelectedLanguage = "vi";
        vm.SelectedTheme = "Light";
        vm.SelectAccentPresetCommand.Execute("#10B981");
        vm.SelectedDensity = "Spacious";
        vm.SelectedTextSize = "Large";

        Assert.Equal("vi", LocalizationManager.Instance.EffectiveLanguage);
        Assert.False(themeManager.IsDarkTheme);
        Assert.Equal("#10B981", vm.AccentColorHex);
        Assert.False(vm.UseSystemAccent);

        // Cancel reverts back to original persisted settings
        vm.CancelCommand.Execute(null);
        Assert.Equal("en", LocalizationManager.Instance.EffectiveLanguage);
        Assert.True(themeManager.IsDarkTheme);

        // Change again and Save -> persists to portable config.json
        vm.SelectedLanguage = "vi";
        vm.SelectedTheme = "Light";
        vm.UseSystemAccent = true;
        vm.SelectAccentPresetCommand.Execute("#7C3AED");
        vm.SelectedBackdrop = "Acrylic";
        vm.SelectedDensity = "Compact";
        vm.SelectedTextSize = "Small";
        vm.EnableAnimations = false;
        vm.ShowSpeedGraphInInspector = false;

        await vm.SaveCommand.ExecuteAsync(null);

        var reloaded = await store.LoadAsync();
        Assert.Equal("vi", reloaded.Language);
        Assert.Equal("Light", reloaded.Theme);
        Assert.Equal("#7C3AED", reloaded.AccentColorHex);
        Assert.Equal("Acrylic", reloaded.WindowBackdrop);
        Assert.Equal("Compact", reloaded.UiDensity);
        Assert.Equal("Small", reloaded.TextSize);
        Assert.False(reloaded.EnableAnimations);
        Assert.False(reloaded.ShowSpeedGraphInInspector);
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
}
