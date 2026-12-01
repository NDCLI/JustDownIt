using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Models;
using JustDownIt.WebApi;
using Xunit;

namespace JustDownIt.Tests.Milestone6;

public sealed class RemoteWebHostServiceTests
{
    private sealed class FakeEngine : IDownloadEngine
    {
        public event EventHandler<EngineSnapshot>? SnapshotUpdated { add { } remove { } }
        public bool IsIdleTimerRunning => false;
        public List<string> Paused { get; } = [];
        public List<string> Resumed { get; } = [];
        public List<string> Canceled { get; } = [];

        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default) =>
            Task.FromResult(new DownloadItem { Id = "dl-web-1", Url = request.Url, Filename = request.Filename ?? "web.zip", Status = DownloadStatus.Queued });

        public Task StartAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task PauseAsync(string downloadId, CancellationToken ct = default) { Paused.Add(downloadId); return Task.CompletedTask; }
        public Task ResumeAsync(string downloadId, CancellationToken ct = default) { Resumed.Add(downloadId); return Task.CompletedTask; }
        public Task CancelAsync(string downloadId, bool deleteFiles = false, CancellationToken ct = default) { Canceled.Add(downloadId); return Task.CompletedTask; }
        public Task RefreshDownloadUrlAsync(string downloadId, string newUrl, IReadOnlyDictionary<string, string>? newHeaders = null, string? cookies = null, CancellationToken ct = default) => Task.CompletedTask;
        public IReadOnlyList<DownloadProgressSnapshot> GetActiveSnapshots() => [];
        public int? GetWorkStealCount(string downloadId) => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeDownloadRepo : IDownloadRepository
    {
        public List<DownloadItem> Items { get; } =
        [
            new DownloadItem { Id = "dl-existing", Filename = "test.iso", Url = "https://example.com/test.iso", Status = DownloadStatus.Paused, TotalBytes = 1024, DownloadedBytes = 512, Category = "Programs" }
        ];
        public List<string> Deleted { get; } = [];

        public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default) => Task.FromResult(Items.Find(i => i.Id == id));
        public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadItem>>(Items);
        public Task UpsertAsync(DownloadItem item, CancellationToken ct = default) => Task.CompletedTask;
        public Task UpdateProgressAsync(string downloadId, long downloadedBytes, DownloadStatus status, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string downloadId, CancellationToken ct = default) { Deleted.Add(downloadId); return Task.CompletedTask; }
        public Task SaveChunksAsync(string downloadId, IReadOnlyList<DownloadChunk> chunks, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadChunk>>([]);
        public Task AppendLogAsync(string downloadId, string level, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(string downloadId, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadLogEntry>>([]);
    }

    private sealed class EmptyRuleRepo : ICategoryRuleRepository
    {
        public Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<CategoryRule>>([]);
        public Task UpsertAsync(CategoryRule rule, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string ruleId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeEco : IEcoPowerService
    {
        public PowerProfile CurrentProfile => PowerProfile.AcPower;
        public EcoPolicy CurrentPolicy => new(PowerProfile.AcPower, 8, 1_048_576, 300, true, false);
        public bool IsBackgroundMode => false;
        public int ActiveDownloadCount => 0;
        public event EventHandler<EcoPolicy>? PolicyChanged { add { } remove { } }
        public EcoPolicy GetEffectivePolicy(int requestedConnections) => CurrentPolicy;
        public void SetActiveDownloadCount(int activeCount) { }
        public void SetBackgroundMode(bool isBackground) { }
        public void RefreshPowerStatus() { }
        public void Dispose() { }
    }

    [Fact]
    public async Task RemoteWebHost_DisabledByDefault_EnforcesApiKeyAndServesRestAndWebUi()
    {
        var settings = new PortableSettings { DefaultDownloadDirectory = Path.GetTempPath() };
        Assert.False(settings.RemoteWebApiEnabled);

        var engine = new FakeEngine();
        var repo = new FakeDownloadRepo();
        await using var host = new RemoteWebHostService(
            engine,
            repo,
            new CategorizationService(new EmptyRuleRepo()),
            new FakeEco(),
            settings);

        Assert.False(host.IsRunning);

        var apiKey = host.GenerateApiKey();
        Assert.Equal(64, apiKey.Length);

        await host.StartAsync("127.0.0.1", 0, apiKey);
        Assert.True(host.IsRunning);
        Assert.NotNull(host.ListeningUrl);

        using var http = new HttpClient { BaseAddress = new Uri(host.ListeningUrl) };

        // 1. Dark Mode Mobile Web UI served on /
        var html = await http.GetStringAsync("/");
        Assert.Contains("JustDownIt Remote", html, StringComparison.Ordinal);

        // 2. Unauthorized without or with invalid API Key
        var unauth = await http.GetAsync("/api/downloads");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        using var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/downloads");
        badReq.Headers.Add("X-Api-Key", "wrong-key");
        var badRes = await http.SendAsync(badReq);
        Assert.Equal(HttpStatusCode.Unauthorized, badRes.StatusCode);

        // 3. Valid X-Api-Key REST endpoints
        http.DefaultRequestHeaders.Add("X-Api-Key", apiKey);

        var list = await http.GetFromJsonAsync<JsonElement[]>("/api/downloads");
        Assert.NotNull(list);
        Assert.Single(list);

        var postRes = await http.PostAsJsonAsync("/api/downloads", new { url = "https://example.com/archive.zip" });
        Assert.Equal(HttpStatusCode.Created, postRes.StatusCode);

        var pauseRes = await http.PostAsync("/api/downloads/dl-existing/pause", null);
        Assert.Equal(HttpStatusCode.OK, pauseRes.StatusCode);
        Assert.Contains("dl-existing", engine.Paused);

        var resumeRes = await http.PostAsync("/api/downloads/dl-existing/resume", null);
        Assert.Equal(HttpStatusCode.OK, resumeRes.StatusCode);
        Assert.Contains("dl-existing", engine.Resumed);

        var delRes = await http.DeleteAsync("/api/downloads/dl-existing");
        Assert.Equal(HttpStatusCode.NoContent, delRes.StatusCode);
        Assert.Contains("dl-existing", engine.Canceled);
        Assert.Contains("dl-existing", repo.Deleted);

        var stats = await http.GetFromJsonAsync<JsonElement>("/api/stats");
        Assert.Equal("AcPower", stats.GetProperty("powerProfile").GetString());

        await host.StopAsync();
        Assert.False(host.IsRunning);
    }
}
