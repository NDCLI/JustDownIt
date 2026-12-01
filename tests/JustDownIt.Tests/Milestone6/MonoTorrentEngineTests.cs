using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Core.Torrent;
using Microsoft.Extensions.Logging.Abstractions;
using MonoTorrent;
using Xunit;

namespace JustDownIt.Tests.Milestone6;

public sealed class MonoTorrentEngineTests : IDisposable
{
    private readonly string _tempDir;

    public MonoTorrentEngineTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_TorrentTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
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

    [Fact]
    public async Task InspectAsync_ReadsMultiFileTorrentAndMagnetLinksCorrectly()
    {
        var sourceDir = Path.Combine(_tempDir, "SampleRelease");
        Directory.CreateDirectory(Path.Combine(sourceDir, "docs"));
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "app.bin"), new byte[16_384]);
        await File.WriteAllBytesAsync(Path.Combine(sourceDir, "docs", "readme.txt"), new byte[2048]);

        var torrentPath = Path.Combine(_tempDir, "sample.torrent");
        var creator = new TorrentCreator();
        creator.Announces.Add(["http://tracker.example.local/announce"]);
        await creator.CreateAsync(new TorrentFileSource(sourceDir), torrentPath);

        await using var engine = new MonoTorrentEngine(new StubDownloadRepo(), NullLogger<MonoTorrentEngine>.Instance);
        Assert.False(engine.IsEngineRunning); // Lazy initialization

        var meta = await engine.InspectAsync(torrentPath);
        Assert.False(meta.IsMagnet);
        Assert.Equal("SampleRelease", meta.Name);
        Assert.False(string.IsNullOrWhiteSpace(meta.InfoHash));
        Assert.Equal(16_384 + 2048, meta.TotalBytes);
        Assert.Equal(2, meta.Files.Count);

        var magnetMeta = await engine.InspectAsync("magnet:?xt=urn:btih:0123456789ABCDEF0123456789ABCDEF01234567&dn=UbuntuISO");
        Assert.True(magnetMeta.IsMagnet);
        Assert.Equal("UbuntuISO", magnetMeta.Name);
        Assert.False(string.IsNullOrWhiteSpace(magnetMeta.InfoHash));
        Assert.False(engine.IsEngineRunning);
    }

    [Fact]
    public void ShouldStopSeeding_EvaluatesShareRatioAccurately()
    {
        Assert.False(MonoTorrentEngine.ShouldStopSeeding(1000, 500, 1.0));
        Assert.True(MonoTorrentEngine.ShouldStopSeeding(1000, 1000, 1.0));
        Assert.True(MonoTorrentEngine.ShouldStopSeeding(1000, 1600, 1.5));
        Assert.False(MonoTorrentEngine.ShouldStopSeeding(1000, 5000, null));
    }
}
