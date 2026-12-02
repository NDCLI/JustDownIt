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
