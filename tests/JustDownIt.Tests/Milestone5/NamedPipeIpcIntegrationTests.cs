using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Ipc;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;
using JustDownIt.NativeHost;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone5;

public sealed class NamedPipeIpcIntegrationTests
{
    private sealed class CapturingEngine : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public List<DownloadRequest> Enqueued { get; } = [];
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
        {
            Enqueued.Add(request);
            return Task.FromResult(new DownloadItem { Id = "dl-ipc-1", Url = request.Url, Filename = request.Filename ?? "file.bin" });
        }

        public Task StartAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) => Task.CompletedTask;
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EmptyRuleRepo : ICategoryRuleRepository
    {
        public Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CategoryRule>>([]);
        public Task UpsertAsync(CategoryRule rule, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string ruleId, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task NativeBridge_CommunicatesWithNamedPipeServerForPingConfigDownloadAndSniffedMedia()
    {
        var pipeName = "JustDownItTestPipe_" + Guid.NewGuid().ToString("N");
        var engine = new CapturingEngine();
        var categorizer = new CategorizationService(new EmptyRuleRepo());
        var settings = new PortableSettings { DefaultDownloadDirectory = Path.GetTempPath(), DefaultMaxConnections = 8 };

        await using var server = new NamedPipeIpcServer(
            engine,
            categorizer,
            settings,
            NullLogger<NamedPipeIpcServer>.Instance,
            pipeName);

        SniffedMediaIpcPayload? sniffed = null;
        server.MediaSniffed += (_, m) => sniffed = m;
        server.Start();
        Assert.True(server.IsRunning);

        var client = new NamedPipeBridgeClient(pipeName, autoLaunchDesktop: false);

        // 1. Ping
        var pongJson = await client.SendAndReceiveAsync("""{"type":"ping","requestId":"r1"}""");
        using (var pongDoc = JsonDocument.Parse(pongJson))
        {
            Assert.Equal("pong", pongDoc.RootElement.GetProperty("type").GetString());
        }

        // 2. Config sync
        var cfgJson = await client.SendAndReceiveAsync("""{"type":"get_config","requestId":"r2"}""");
        var cfg = JsonSerializer.Deserialize<BrowserConfigSyncPayload>(cfgJson);
        Assert.NotNull(cfg);
        Assert.Equal("config_sync", cfg.Type);
        Assert.Equal(5_242_880, cfg.MinFileSizeBytes);

        // 3. Add download
        var addPayload = JsonSerializer.Serialize(new
        {
            type = "add_download",
            requestId = "r3",
            url = "https://cdn.example.com/sdk.zip",
            filename = "sdk.zip",
            cookies = "sid=secret",
            userAgent = "TestBrowser/1.0",
            referer = "https://example.com/"
        });
        var ackJson = await client.SendAndReceiveAsync(addPayload);
        var ack = JsonSerializer.Deserialize<IpcAckPayload>(ackJson);
        Assert.NotNull(ack);
        Assert.True(ack.Ok);
        Assert.Equal("dl-ipc-1", ack.DownloadId);
        Assert.Single(engine.Enqueued);
        Assert.Equal("sid=secret", engine.Enqueued[0].Cookies);
        Assert.Equal("Archives", engine.Enqueued[0].Category);

        // 4. Sniffed media
        var mediaPayload = JsonSerializer.Serialize(new
        {
            type = "sniffed_media",
            requestId = "r4",
            pageUrl = "https://video.example.com/watch",
            pageTitle = "Demo",
            streamUrl = "https://cdn.example.com/master.m3u8",
            streamType = "hls"
        });
        var mediaAckJson = await client.SendAndReceiveAsync(mediaPayload);
        var mediaAck = JsonSerializer.Deserialize<IpcAckPayload>(mediaAckJson);
        Assert.NotNull(mediaAck);
        Assert.True(mediaAck.Ok);
        Assert.NotNull(sniffed);
        Assert.Equal("hls", sniffed.StreamType);

        await server.StopAsync();
        Assert.False(server.IsRunning);
    }
}
