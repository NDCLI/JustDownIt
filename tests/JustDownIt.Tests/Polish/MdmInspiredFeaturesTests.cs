using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Media;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class MdmInspiredFeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public MdmInspiredFeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_MdmFeatures_" + Guid.NewGuid().ToString("N"));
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
    public void VideoOverlayManifestAndYtDlpFormatPresets_WorkCorrectly()
    {
        var installer = new NativeMessagingInstaller();
        var stagedDir = installer.EnsureExtensionDirectorySynchronized();
        Assert.True(File.Exists(Path.Combine(stagedDir, "video-overlay.js")));

        using var manifestDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(stagedDir, "manifest.json")));
        var scripts = manifestDoc.RootElement.GetProperty("content_scripts").EnumerateArray().ToList();
        Assert.Contains(scripts, cs =>
            cs.GetProperty("js").EnumerateArray().Any(j => j.GetString() == "video-overlay.js") &&
            cs.TryGetProperty("all_frames", out var af) && af.GetBoolean());

        var mediaEngine = new YtDlpMediaEngine(new StubDownloadRepo());
        var args1080 = mediaEngine.BuildDownloadArguments(
            new MediaDownloadRequest("https://youtu.be/dQw4w9WgXcQ", _tempDir, FormatId: "1080p"),
            ffmpegDirectory: _tempDir);
        var args720 = mediaEngine.BuildDownloadArguments(
            new MediaDownloadRequest("https://youtu.be/dQw4w9WgXcQ", _tempDir, FormatId: "720p"),
            ffmpegDirectory: _tempDir);
        var argsBestMuxed = mediaEngine.BuildDownloadArguments(
            new MediaDownloadRequest("https://youtu.be/dQw4w9WgXcQ", _tempDir, FormatId: "best"),
            ffmpegDirectory: _tempDir);
        var argsBestProgressive = mediaEngine.BuildDownloadArguments(
            new MediaDownloadRequest("https://youtu.be/dQw4w9WgXcQ", _tempDir, FormatId: "best"),
            ffmpegDirectory: null);
        var argsMp3 = mediaEngine.BuildDownloadArguments(new MediaDownloadRequest("https://youtu.be/dQw4w9WgXcQ", _tempDir, AudioExtractFormat: "mp3"));

        Assert.Contains("height<=1080", args1080, StringComparison.Ordinal);
        Assert.Contains("height<=720", args720, StringComparison.Ordinal);
        Assert.Contains("bestvideo+bestaudio/best", argsBestMuxed, StringComparison.Ordinal);
        Assert.Contains("best[ext=mp4]/best", argsBestProgressive, StringComparison.Ordinal);
        Assert.DoesNotContain("--merge-output-format", argsBestProgressive, StringComparison.Ordinal);
        Assert.Contains("--audio-format mp3", argsMp3, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThemePresetsAndDeepCustomColorOverrides_BuildDistinctPalettesAndPersist()
    {
        Assert.True(AppearancePaletteBuilder.BuiltInPresets.Count >= 8);

        var emerald = AppearancePaletteBuilder.Build(true, null, 1.0, "None", 1.0, 0.08, themePreset: "Emerald");
        var aero = AppearancePaletteBuilder.Build(true, null, 1.0, "Acrylic", 1.0, 0.08, themePreset: "Aero");
        var dracula = AppearancePaletteBuilder.Build(true, null, 1.0, "None", 1.0, 0.08, themePreset: "Dracula");

        Assert.NotEqual(emerald.EffectiveProgressFill, aero.EffectiveProgressFill);
        Assert.NotEqual(emerald.WindowSurface, dracula.WindowSurface);

        // Deep custom color override takes precedence over preset defaults
        var custom = AppearancePaletteBuilder.Build(
            isDark: true,
            accentHex: "#FF00AA",
            windowOpacity: 1.0,
            backdropType: "None",
            cardOpacity: 1.0,
            cardTintStrength: 0.0,
            themePreset: "Default",
            customSurfaceHex: "#101218",
            customCardHex: "#181C26",
            customProgressHex: "#00FF99");
        Assert.Equal(System.Windows.Media.Color.FromRgb(0x00, 0xFF, 0x99), custom.EffectiveProgressFill);

        // SettingsViewModel applies theme preset, custom overrides, and persists cleanly
        var configPath = Path.Combine(_tempDir, "theme_settings.json");
        var store = new PortableSettingsStore(configPath);
        var settings = new PortableSettings();
        using var themeManager = new ThemeManagerService();
        using var vm = new SettingsViewModel(
            settings,
            store,
            new TokenBucketBandwidthLimiter(),
            themeManager,
            new StubStartup(),
            new StubClipboard());

        vm.ApplyThemePresetCommand.Execute("Dracula");
        Assert.Equal("Dracula", vm.SelectedThemePreset);
        Assert.Equal("#BD93F9", vm.AccentColorHex);

        vm.CustomProgressColorHex = "#22D3EE";
        vm.SelectedFontFamily = "Consolas";
        vm.ButtonCornerRadius = 11;
        await vm.SaveCommand.ExecuteAsync(null);

        var reloaded = await store.LoadAsync();
        Assert.Equal("Dracula", reloaded.ThemePreset);
        Assert.Equal("#22D3EE", reloaded.CustomProgressColorHex);
        Assert.Equal("Consolas", reloaded.FontFamilyName);
        Assert.Equal(11, reloaded.ButtonCornerRadius);
    }

    [Fact]
    public async Task TorrentSelectionViewModel_SupportsFileByFileFiltersPrioritiesSequentialAndLiveEdit()
    {
        var stubTorrent = new FakeTorrentEngine();
        using var vm = new TorrentSelectionViewModel(stubTorrent, new PortableSettings { DefaultDownloadDirectory = _tempDir });

        vm.SourceInput = "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567&dn=SamplePack";
        await vm.InspectCommand.ExecuteAsync(null);

        Assert.Equal(4, vm.Files.Count);
        Assert.Contains("4 / 4", vm.SelectionSummary, StringComparison.Ordinal);

        // Quick-select Video only -> selects .mkv and .mp4 (2 files)
        vm.SelectVideoOnlyCommand.Execute(null);
        Assert.Equal(2, vm.Files.Count(static f => f.IsSelected));
        Assert.Equal(TorrentFilePriority.DoNotDownload, vm.Files.Single(f => f.RelativePath.EndsWith(".srt", StringComparison.Ordinal)).Priority);

        // Changing priority to High automatically re-checks the file
        var subFile = vm.Files.Single(f => f.RelativePath.EndsWith(".srt", StringComparison.Ordinal));
        subFile.Priority = TorrentFilePriority.High;
        Assert.True(subFile.IsSelected);

        // Search filter narrows visible grid without losing hidden file selections
        vm.FileSearchQuery = "episode";
        Assert.Single(vm.Files);
        vm.FileSearchQuery = string.Empty;
        Assert.Equal(4, vm.Files.Count);

        // Start passes exact FilePriorities and SequentialDownload flag
        vm.SequentialDownload = true;
        await vm.StartCommand.ExecuteAsync(null);

        Assert.NotNull(stubTorrent.LastStartRequest);
        Assert.True(stubTorrent.LastStartRequest!.SequentialDownload);
        Assert.Equal(TorrentFilePriority.High, stubTorrent.LastStartRequest.FilePriorities![2]);
        Assert.Equal(TorrentFilePriority.DoNotDownload, stubTorrent.LastStartRequest.FilePriorities![3]);

        // Live edit mode on existing torrent updates selection via UpdateTorrentFileSelectionAsync
        await vm.LoadExistingTorrentFilesAsync("dl-torrent-1", "SamplePack");
        Assert.True(vm.IsEditingExistingTorrent);
        vm.SelectAudioOnlyCommand.Execute(null);
        await vm.StartCommand.ExecuteAsync(null);

        Assert.Equal("dl-torrent-1", stubTorrent.LastUpdatedDownloadId);
        Assert.Equal(TorrentFilePriority.Normal, stubTorrent.LastUpdatedPriorities![3]); // .flac
        Assert.Equal(TorrentFilePriority.DoNotDownload, stubTorrent.LastUpdatedPriorities[0]); // .mkv
    }

    private sealed class FakeTorrentEngine : ITorrentEngine
    {
        public event EventHandler<TorrentProgressSnapshot>? TorrentProgressUpdated { add { } remove { } }
        public bool IsEngineRunning => true;
        public TorrentStartRequest? LastStartRequest { get; private set; }
        public string? LastUpdatedDownloadId { get; private set; }
        public IReadOnlyDictionary<int, TorrentFilePriority>? LastUpdatedPriorities { get; private set; }

        private static readonly IReadOnlyList<TorrentFileEntry> SampleFiles =
        [
            new(0, "Show/episode01.mkv", 1_500_000_000, true, TorrentFilePriority.Normal, 45.0),
            new(1, "Show/trailer.mp4", 120_000_000, true, TorrentFilePriority.Normal, 100.0),
            new(2, "Show/subs.srt", 85_000, true, TorrentFilePriority.Normal, 100.0),
            new(3, "OST/theme.flac", 42_000_000, true, TorrentFilePriority.Normal, 0.0)
        ];

        public Task<TorrentMetadata> InspectAsync(string sourcePathOrMagnet, CancellationToken ct = default) =>
            Task.FromResult(new TorrentMetadata(sourcePathOrMagnet, sourcePathOrMagnet.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase), "SamplePack", "0123456789abcdef0123456789abcdef01234567", -1, []));

        public Task<TorrentMetadata> InspectMagnetMetadataAsync(string magnetUri, IProgress<string>? statusProgress = null, CancellationToken ct = default)
        {
            statusProgress?.Report("Loaded 4 files.");
            return Task.FromResult(new TorrentMetadata(magnetUri, true, "SamplePack", "0123456789abcdef0123456789abcdef01234567", SampleFiles.Sum(static f => f.LengthBytes), SampleFiles));
        }

        public Task<IReadOnlyList<TorrentFileEntry>> GetTorrentFilesAsync(string downloadId, CancellationToken ct = default) =>
            Task.FromResult(SampleFiles);

        public Task UpdateTorrentFileSelectionAsync(string downloadId, IReadOnlyDictionary<int, TorrentFilePriority> filePriorities, CancellationToken ct = default)
        {
            LastUpdatedDownloadId = downloadId;
            LastUpdatedPriorities = filePriorities;
            return Task.CompletedTask;
        }

        public Task<DownloadItem> StartTorrentAsync(TorrentStartRequest request, CancellationToken ct = default)
        {
            LastStartRequest = request;
            return Task.FromResult(new DownloadItem { Id = "dl-torrent-1", Filename = "SamplePack", Protocol = DownloadProtocol.Torrent });
        }

        public Task PauseTorrentAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeTorrentAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task StopAndRemoveTorrentAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<TorrentProgressSnapshot> GetActiveTorrents() => [];
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubDownloadRepo : IDownloadRepository
    {
        public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default) => Task.FromResult<DownloadItem?>(null);
        public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadItem>>([]);
        public Task UpsertAsync(DownloadItem item, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateProgressAsync(string downloadId, long downloadedBytes, DownloadStatus status, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveChunksAsync(string downloadId, IReadOnlyList<DownloadChunk> chunks, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadChunk>>([]);
        public Task AppendLogAsync(string downloadId, string level, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(string downloadId, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadLogEntry>>([]);
    }

    private sealed class StubStartup : IStartupRegistryService
    {
        public bool IsEnabled() => false;
        public void SetEnabled(bool enable, string executablePath) { }
    }

    private sealed class StubClipboard : IClipboardMonitorService
    {
        public bool IsMonitoring => false;
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected { add { } remove { } }
        public void Start() { }
        public void Stop() { }
        public void Dispose() { }
    }
}
