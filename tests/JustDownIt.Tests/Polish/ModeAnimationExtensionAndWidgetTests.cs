using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class ModeAnimationExtensionAndWidgetTests : IDisposable
{
    private readonly string _tempDir;

    public ModeAnimationExtensionAndWidgetTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_ExtWidget_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task MiniWidgetViewModel_CyclesAndPersistsAllFiveModes()
    {
        var configPath = Path.Combine(_tempDir, "widget_config.json");
        var store = new PortableSettingsStore(configPath);
        var settings = new PortableSettings { PerformanceMode = DownloadPerformanceMode.Eco };
        using var eco = new EcoPowerService(new AcPowerProvider(), new NoOpQoS(), settings);
        var vm = new MiniWidgetViewModel(new NoOpEngine(), new NoOpNavigator(), settings, eco, store);

        Assert.Equal("Eco", vm.ModeShortLabel);

        await vm.CyclePerformanceModeCommand.ExecuteAsync(null);
        Assert.Equal(DownloadPerformanceMode.Balance, vm.CurrentPerformanceMode);
        Assert.Equal("Bal", vm.ModeShortLabel);

        await vm.CyclePerformanceModeCommand.ExecuteAsync(null);
        Assert.Equal(DownloadPerformanceMode.Turbo, vm.CurrentPerformanceMode);
        Assert.Equal("Turbo", vm.ModeShortLabel);

        await vm.CyclePerformanceModeCommand.ExecuteAsync(null);
        Assert.Equal(DownloadPerformanceMode.Heavy24x7, vm.CurrentPerformanceMode);
        Assert.Equal("24/7", vm.ModeShortLabel);

        await vm.CyclePerformanceModeCommand.ExecuteAsync(null);
        Assert.Equal(DownloadPerformanceMode.Auto, vm.CurrentPerformanceMode);
        Assert.Equal("Auto", vm.ModeShortLabel);

        var reloaded = await store.LoadAsync();
        Assert.Equal(DownloadPerformanceMode.Auto, reloaded.PerformanceMode);

        // Verify distinct semantic colors across all 5 modes for sliding animation
        var colors = new HashSet<string>
        {
            ModeSwitcherControl.GetColorForMode(DownloadPerformanceMode.Eco).ToString(CultureInfo.InvariantCulture),
            ModeSwitcherControl.GetColorForMode(DownloadPerformanceMode.Balance).ToString(CultureInfo.InvariantCulture),
            ModeSwitcherControl.GetColorForMode(DownloadPerformanceMode.Turbo).ToString(CultureInfo.InvariantCulture),
            ModeSwitcherControl.GetColorForMode(DownloadPerformanceMode.Heavy24x7).ToString(CultureInfo.InvariantCulture),
            ModeSwitcherControl.GetColorForMode(DownloadPerformanceMode.Auto).ToString(CultureInfo.InvariantCulture)
        };
        Assert.Equal(5, colors.Count);
    }

    [Fact]
    public void NativeMessagingInstaller_DiscoversExtensionIdAndBuildsMultiOriginManifest_AndManifestKeyMatchesDeterministicId()
    {
        var installer = new NativeMessagingInstaller();

        // 1. Multi-origin manifest contains both deterministic ID and custom ID without duplicates
        var json = installer.BuildChromiumManifestJson(
            @"C:\Apps\JustDownIt\JustDownIt.NativeHost.exe",
            [NativeMessagingInstaller.DefaultDeterministicExtensionId, "abcdefghijklmnopabcdefghijklmnop", NativeMessagingInstaller.DefaultDeterministicExtensionId]);
        using var doc = JsonDocument.Parse(json);
        var origins = doc.RootElement.GetProperty("allowed_origins");
        Assert.Equal(2, origins.GetArrayLength());

        // 2. Discovers existing JustDownIt extension from Chromium Preferences JSON
        const string samplePrefs = """
        {
          "extensions": {
            "settings": {
              "zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz": {
                "path": "C:\\Portable\\JustDownIt\\extension",
                "manifest": { "name": "JustDownIt Browser Integration" }
              }
            }
          }
        }
        """;
        using var prefDoc = JsonDocument.Parse(samplePrefs);
        var foundId = NativeMessagingInstaller.FindJustDownItExtensionIdInPreferencesJson(prefDoc.RootElement);
        Assert.Equal("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", foundId);

        // 3. Verify staged extension sync & manifest.json public key hashes to the exact deterministic Extension ID!
        var stagedDir = installer.EnsureExtensionDirectorySynchronized();
        var manifestPath = Path.Combine(stagedDir, "manifest.json");
        Assert.True(File.Exists(manifestPath), $"Expected staged extension manifest at {manifestPath}");
        using var extDoc = JsonDocument.Parse(File.ReadAllText(manifestPath));
        var pubKeyB64 = extDoc.RootElement.GetProperty("key").GetString();
        Assert.False(string.IsNullOrWhiteSpace(pubKeyB64));
        var der = Convert.FromBase64String(pubKeyB64!);
        var hash = SHA256.HashData(der);
        var chars = new char[32];
        for (var i = 0; i < 16; i++)
        {
            chars[i * 2] = (char)('a' + ((hash[i] >> 4) & 0xF));
            chars[(i * 2) + 1] = (char)('a' + (hash[i] & 0xF));
        }

        Assert.Equal(NativeMessagingInstaller.DefaultDeterministicExtensionId, new string(chars));

        // 4. Verify MV3 Chromium compliance: background.service_worker present, background.scripts absent
        var bg = extDoc.RootElement.GetProperty("background");
        Assert.Equal("background.js", bg.GetProperty("service_worker").GetString());
        Assert.False(bg.TryGetProperty("scripts", out _), "Chromium MV3 rejects background.scripts alongside service_worker.");
    }

    [Fact]
    public async Task SettingsViewModel_DoesNotBlockUiThreadWithBrowserScan_AndModeSwitcherNeverFreezesDispatcherWhenHidden()
    {
        // 1. SettingsViewModel must NOT invoke disk/registry browser scan synchronously during construction/LoadFromSettings
        var configPath = Path.Combine(_tempDir, "settings_fast.json");
        var store = new PortableSettingsStore(configPath);
        var settings = new PortableSettings();
        var stubInstaller = new TrackingNativeInstaller();
        using var themeManager = new ThemeManagerService();
        using var vm = new SettingsViewModel(
            settings,
            store,
            new TokenBucketBandwidthLimiter(),
            themeManager,
            new NoOpStartup(),
            new NoOpClipboard(),
            nativeMessagingInstaller: stubInstaller);

        Assert.Equal(0, stubInstaller.DetectCallCount);
        await vm.RefreshDetectedBrowsersCommand.ExecuteAsync(null);
        Assert.Equal(1, stubInstaller.DetectCallCount);

        // 2. ModeSwitcherControl inside a collapsed container (ActualWidth == 0) must NEVER starve DispatcherPriority.Input
        Exception? staException = null;
        var inputProcessed = false;
        var sta = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            try
            {
                var switcher = new ModeSwitcherControl
                {
                    Visibility = System.Windows.Visibility.Collapsed
                };
                var host = new System.Windows.Window
                {
                    Width = 400,
                    Height = 200,
                    WindowStyle = System.Windows.WindowStyle.None,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                    Left = -20000,
                    Top = -20000,
                    Content = switcher
                };

                host.Show();
                switcher.SelectedMode = DownloadPerformanceMode.Eco;
                switcher.SelectedMode = DownloadPerformanceMode.Turbo;
                switcher.SelectedMode = DownloadPerformanceMode.Auto;

                // Queue an Input-priority callback; before the fix, the infinite Loaded loop starved Input forever!
                var frame = new System.Windows.Threading.DispatcherFrame();
                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
                {
                    inputProcessed = true;
                    frame.Continue = false;
                });
                System.Windows.Threading.Dispatcher.PushFrame(frame);

                host.Close();
            }
            catch (Exception ex)
            {
                staException = ex;
            }
            finally
            {
                dispatcher.InvokeShutdown();
            }
        });

        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        Assert.True(sta.Join(TimeSpan.FromSeconds(5)), "ModeSwitcherControl froze the WPF Dispatcher thread!");
        Assert.Null(staException);
        Assert.True(inputProcessed);
    }

    [Fact]
    public void Release002AuditFixes_MediaRouting_CookieJar_AndUpdaterScript_WorkAsExpected()
    {
        // 1. Media platform & HLS/DASH URL detection routes to yt-dlp instead of HTTP direct download
        Assert.True(NamedPipeIpcServer.IsMediaPlatformOrStreamUrl(new Uri("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), "youtube", "video/mp4"));
        Assert.True(NamedPipeIpcServer.IsMediaPlatformOrStreamUrl(new Uri("https://cdn.example.com/live/master.m3u8"), null, "application/vnd.apple.mpegurl"));
        Assert.True(NamedPipeIpcServer.IsMediaPlatformOrStreamUrl(new Uri("https://www.tiktok.com/@user/video/12345"), null, null));
        Assert.False(NamedPipeIpcServer.IsMediaPlatformOrStreamUrl(new Uri("https://download.example.com/archive.zip"), null, "application/zip"));

        // 2. Netscape cookie jar writer for yt-dlp --cookies
        var cookiePath = JustDownIt.Core.Media.YtDlpMediaEngine.WriteTemporaryNetscapeCookieFile(
            "https://www.youtube.com/watch?v=abc",
            "SID=test123; HSID=xyz789");
        Assert.False(string.IsNullOrWhiteSpace(cookiePath));
        try
        {
            var content = File.ReadAllText(cookiePath!);
            Assert.Contains("# Netscape HTTP Cookie File", content, StringComparison.Ordinal);
            Assert.Contains(".youtube.com\tTRUE\t/\tTRUE\t2147483647\tSID\ttest123", content, StringComparison.Ordinal);
            Assert.Contains("HSID\txyz789", content, StringComparison.Ordinal);
        }
        finally
        {
            if (File.Exists(cookiePath))
            {
                File.Delete(cookiePath);
            }
        }

        // 3. Portable swap updater script stops NativeHost, preserves torrent-cache, and retries locked files
        var script = JustDownIt.Core.Updates.GitHubAppUpdater.BuildPortableSwapScript(
            currentPid: 12345,
            sourceDir: @"C:\Temp\src",
            targetDir: @"C:\Apps\JustDownIt",
            relaunchExePath: @"C:\Apps\JustDownIt\JustDownIt.exe",
            cleanupRoot: @"C:\Temp");
        Assert.Contains("JustDownIt.NativeHost", script, StringComparison.Ordinal);
        Assert.Contains("torrent-cache", script, StringComparison.Ordinal);
        Assert.Contains("Copy-WithRetry", script, StringComparison.Ordinal);

        // 4. AppPaths writability probe + updater prefers Inno Setup installer when install dir is read-only (e.g. Program Files)
        Assert.True(JustDownIt.Core.AppPaths.IsDirectoryWritable(_tempDir));
        Assert.False(JustDownIt.Core.AppPaths.IsDirectoryWritable(Path.Combine(_tempDir, "non_existent_dir")));
        Assert.True(
            JustDownIt.Core.Updates.GitHubAppUpdater.ScoreReleaseAsset("JustDownIt-0.0.2-win-x64-setup.exe", preferInstaller: true) >
            JustDownIt.Core.Updates.GitHubAppUpdater.ScoreReleaseAsset("JustDownIt-0.0.2-win-x64-portable.zip", preferInstaller: true));
        Assert.True(
            JustDownIt.Core.Updates.GitHubAppUpdater.ScoreReleaseAsset("JustDownIt-0.0.2-win-x64-portable.zip", preferInstaller: false) >
            JustDownIt.Core.Updates.GitHubAppUpdater.ScoreReleaseAsset("JustDownIt-0.0.2-win-x64-setup.exe", preferInstaller: false));
    }

    private sealed class TrackingNativeInstaller : INativeMessagingInstaller
    {
        public int DetectCallCount;
        public string BuildChromiumManifestJson(string nativeHostExePath, string extensionId) => "{}";
        public string BuildChromiumManifestJson(string nativeHostExePath, IEnumerable<string> extensionIds) => "{}";
        public string BuildFirefoxManifestJson(string nativeHostExePath, string firefoxAddonId) => "{}";
        public IReadOnlyList<DetectedBrowserInfo> DetectInstalledBrowsers()
        {
            Interlocked.Increment(ref DetectCallCount);
            return [];
        }

        public string EnsureExtensionDirectorySynchronized() => string.Empty;
        public BrowserAutoInstallResult AutoDetectAndInstallAll(string? customExtensionId = null, bool openBrowserExtensionPages = false) =>
            new([], 0, string.Empty, NativeMessagingInstaller.DefaultDeterministicExtensionId, "OK");
        public bool SyncExtensionAndHostOnStartup() => true;
        public IReadOnlyList<string> InstallAll(string chromeExtensionId, string firefoxAddonId = NativeMessagingInstaller.DefaultFirefoxAddonId) => [];
        public void UninstallAll() { }
    }

    private sealed class NoOpStartup : IStartupRegistryService
    {
        public bool IsEnabled() => false;
        public void SetEnabled(bool enable, string executablePath) { }
    }

    private sealed class NoOpClipboard : IClipboardMonitorService
    {
        public bool IsMonitoring => false;
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }

    private sealed class AcPowerProvider : ISystemPowerStatusProvider
    {
        public event EventHandler? PowerModeChanged { add { } remove { } }
        public SystemPowerSnapshot GetPowerStatus() => new(true, false, 100, false);
        public void Dispose() { }
    }

    private sealed class NoOpQoS : IEcoQoSController
    {
        public bool IsSupported => true;
        public bool IsEcoModeEnabled { get; private set; }
        public bool SetEcoMode(bool enable)
        {
            IsEcoModeEnabled = enable;
            return true;
        }
    }

    private sealed class NoOpEngine : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default) => Task.FromResult(new DownloadItem());
        public Task StartAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class NoOpNavigator : IWindowNavigator
    {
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
        public void ShowBrowserDownloadPopup(BrowserDownloadInterceptedEventArgs args) { }
        public void SetMiniWidgetVisible(bool visible) { }
        public void SetDropZoneVisible(bool visible) { }
        public void CloseAuxiliaryWindows() { }
        public void RequestExitApplication() { }
        public void OpenFile(string filePath) { }
        public void OpenContainingFolder(string filePath) { }
    }
}
