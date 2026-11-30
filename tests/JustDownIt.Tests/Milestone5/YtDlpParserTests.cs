using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Media;
using JustDownIt.Core.Models;
using Xunit;

namespace JustDownIt.Tests.Milestone5;

public sealed class YtDlpParserTests
{
    private sealed class StubRepo : IDownloadRepository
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
    public void ParseInfoJson_Extracts4k8kHdrFormatsAndSubtitles()
    {
        const string json = """
            {
              "title": "Demo 8K HDR",
              "uploader": "Creator",
              "duration": 185.5,
              "formats": [
                { "format_id": "140", "ext": "m4a", "acodec": "mp4a.40.2", "vcodec": "none", "filesize": 3200000 },
                { "format_id": "313", "ext": "webm", "width": 3840, "height": 2160, "fps": 60, "vcodec": "vp9.2", "acodec": "none", "dynamic_range": "HDR10", "filesize": 250000000 },
                { "format_id": "402", "ext": "mp4", "width": 7680, "height": 4320, "fps": 60, "vcodec": "av01.0.16M.10", "acodec": "none", "dynamic_range": "HDR10+", "filesize_approx": 600000000 }
              ],
              "subtitles": {
                "en": [],
                "vi": []
              }
            }
            """;

        var info = YtDlpParser.ParseInfoJson(json, "https://video.example/watch");
        Assert.Equal("Demo 8K HDR", info.Title);
        Assert.Equal(3, info.Formats.Count);
        Assert.Equal(4320, info.Formats[0].Height); // sorted descending
        Assert.Contains("HDR10+", info.Formats[0].DisplayLabel, StringComparison.Ordinal);
        Assert.Equal(["en", "vi"], info.AvailableSubtitles);
    }

    [Fact]
    public void TryParseProgressLine_ParsesPercentBytesSpeedAndEta()
    {
        const string line = "[download]  42.5% of ~100.00MiB at   10.00MiB/s ETA 00:08";
        Assert.True(YtDlpParser.TryParseProgressLine(line, out var update));
        Assert.NotNull(update);
        Assert.Equal(42.5, update.Percent, precision: 2);
        Assert.Equal(100L * 1_048_576, update.TotalBytes);
        Assert.Equal(10.0 * 1_048_576, update.SpeedBytesPerSecond, precision: 0);
        Assert.Equal(TimeSpan.FromSeconds(8), update.Eta);
    }

    [Fact]
    public void BuildDownloadArguments_ConstructsMuxingAudioExtractAndSubtitleFlags()
    {
        var engine = new YtDlpMediaEngine(new StubRepo());

        var videoArgs = engine.BuildDownloadArguments(
            new MediaDownloadRequest("https://example.com/v", @"C:\Downloads", FormatId: "313", EmbedSubtitles: true, SubtitleLanguages: "en,vi"),
            @"C:\JustDownIt\bin");

        Assert.Contains("-f \"313+bestaudio/best\"", videoArgs, StringComparison.Ordinal);
        Assert.Contains("--ffmpeg-location \"C:\\JustDownIt\\bin\"", videoArgs, StringComparison.Ordinal);
        Assert.Contains("--write-subs --sub-langs \"en,vi\" --embed-subs", videoArgs, StringComparison.Ordinal);

        var audioArgs = engine.BuildDownloadArguments(
            new MediaDownloadRequest("https://example.com/v", @"C:\Downloads", AudioExtractFormat: "flac"));

        Assert.Contains("-x --audio-format flac", audioArgs, StringComparison.Ordinal);
    }
}
