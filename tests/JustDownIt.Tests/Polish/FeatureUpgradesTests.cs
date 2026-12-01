using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Ipc;
using JustDownIt.Core.Models;
using JustDownIt.Core.Protocols;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class FeatureUpgradesTests : IDisposable
{
    private readonly string _tempDir;

    public FeatureUpgradesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_Upgrades_" + Guid.NewGuid().ToString("N"));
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
                // Best effort temp cleanup.
            }
        }
    }

    [Fact]
    public void GeneratedIconsAndGreenRedToggleSwitchStyle_Exist()
    {
        var repoRoot = FindRepoRoot();
        var icoPath = Path.Combine(repoRoot, "src", "JustDownIt.Desktop", "Resources", "AppIcon.ico");
        var ext128Path = Path.Combine(repoRoot, "src", "JustDownIt.BrowserExtension", "icons", "icon128.png");
        var stylesPath = Path.Combine(repoRoot, "src", "JustDownIt.Desktop", "Themes", "AppStyles.xaml");

        Assert.True(File.Exists(icoPath), "AppIcon.ico should exist.");
        Assert.True(new FileInfo(icoPath).Length > 10_000);
        Assert.True(File.Exists(ext128Path), "Extension icon128.png should exist.");

        var stylesXaml = File.ReadAllText(stylesPath);
        Assert.Contains("TargetType=\"{x:Type CheckBox}\"", stylesXaml, StringComparison.Ordinal);
        Assert.Contains("#FF16A34A", stylesXaml, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("#FFDC2626", stylesXaml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BrowserDownloadPopupViewModel_ProbesCalculatesEta_AndRespectsCancelVsDownload()
    {
        var engine = new FakeEngine();
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            DefaultMaxConnections = 8,
            GlobalSpeedLimitBps = 10 * 1024 * 1024 // 10 MB/s -> ~10s for 100 MB
        };

        var vm = new BrowserDownloadPopupViewModel(
            engine,
            [new FakeProbeHandler(100L * 1024 * 1024, "ubuntu-24.04.iso")],
            new FakeCategorizer(_tempDir),
            settings,
            new FakeLocalization());

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Referer"] = "https://example.org/releases",
            ["User-Agent"] = "TestBrowser/1.0"
        };

        var args = new BrowserDownloadInterceptedEventArgs(
            url: "https://example.org/download?id=99",
            filename: "download.bin",
            saveDirectory: _tempDir,
            category: "General",
            reportedFileSize: -1,
            headers: headers,
            cookies: "session=abc123",
            mimeType: "application/x-iso9660-image");

        await vm.InitializeAsync(args);

        Assert.Equal("ubuntu-24.04.iso", vm.Filename);
        Assert.Equal(100L * 1024 * 1024, vm.TotalBytes);
        Assert.Contains("100.00 MB", vm.FileSizeDisplay, StringComparison.Ordinal);
        Assert.Contains("00:10", vm.EstimatedTimeDisplay, StringComparison.Ordinal);

        bool? closedResult = null;
        vm.CloseRequested += (_, confirmed) => closedResult = confirmed;

        vm.CancelCommand.Execute(null);
        Assert.False(closedResult);
        Assert.Empty(engine.EnqueuedRequests);

        var customDir = Path.Combine(_tempDir, "CustomFolder");
        vm.SaveDirectory = customDir;
        await vm.DownloadCommand.ExecuteAsync(null);

        Assert.True(closedResult);
        var req = Assert.Single(engine.EnqueuedRequests);
        Assert.Equal("ubuntu-24.04.iso", req.Filename);
        Assert.Equal(customDir, req.SaveDirectory);
        Assert.Equal("session=abc123", req.Cookies);
        Assert.True(req.AutoStart);
        Assert.NotNull(req.Headers);
        Assert.Equal("https://example.org/releases", req.Headers!["Referer"]);
    }

    [Fact]
    public async Task NamedPipeIpcServer_RaisesDownloadIntercepted_WhenPromptEnabled()
    {
        var engine = new FakeEngine();
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            PromptOnBrowserDownload = true
        };

        await using var server = new NamedPipeIpcServer(
            engine,
            new FakeCategorizer(_tempDir),
            settings,
            NullLogger<NamedPipeIpcServer>.Instance,
            "JustDownIt_TestPipe_" + Guid.NewGuid().ToString("N"));

        BrowserDownloadInterceptedEventArgs? intercepted = null;
        server.DownloadIntercepted += (_, e) => intercepted = e;

        var payload = """
            {
              "type": "add_download",
              "requestId": "req-1",
              "url": "https://cdn.example.com/archive.zip",
              "filename": "archive.zip",
              "cookies": "auth=xyz",
              "referer": "https://example.com/",
              "fileSize": 10485760
            }
            """;

        var responseJson = await server.ProcessMessageAsync(payload, CancellationToken.None);
        Assert.Contains("Prompting", responseJson, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(intercepted);
        Assert.Equal("archive.zip", intercepted!.Filename);
        Assert.Equal(10_485_760, intercepted.ReportedFileSize);
        Assert.Equal("auth=xyz", intercepted.Cookies);
        Assert.Empty(engine.EnqueuedRequests);
    }

    [Fact]
    public async Task NamedPipeIpcServer_LoopbackBridge_AllowsExtensionOrigin_AndBlocksUntrustedOrigin()
    {
        var engine = new FakeEngine();
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            PromptOnBrowserDownload = true
        };

        await using var server = new NamedPipeIpcServer(
            engine,
            new FakeCategorizer(_tempDir),
            settings,
            NullLogger<NamedPipeIpcServer>.Instance,
            "JustDownIt_TestPipe_" + Guid.NewGuid().ToString("N"),
            loopbackBridgePort: 0);

        BrowserDownloadInterceptedEventArgs? intercepted = null;
        server.DownloadIntercepted += (_, e) => intercepted = e;

        server.Start();
        Assert.NotNull(server.ListeningLoopbackPort);
        var endpoint = new Uri($"http://127.0.0.1:{server.ListeningLoopbackPort!.Value}/ipc", UriKind.Absolute);

        using var http = new HttpClient();

        using (var badReq = new HttpRequestMessage(HttpMethod.Post, endpoint))
        {
            badReq.Headers.TryAddWithoutValidation("Origin", "https://evil.example");
            badReq.Content = new StringContent("""{"type":"ping","requestId":"1"}""", Encoding.UTF8, "application/json");
            using var badResp = await http.SendAsync(badReq);
            Assert.Equal(HttpStatusCode.Forbidden, badResp.StatusCode);
        }

        using (var pingReq = new HttpRequestMessage(HttpMethod.Post, endpoint))
        {
            pingReq.Headers.TryAddWithoutValidation("Origin", "chrome-extension://abcdefghijklmnop");
            pingReq.Content = new StringContent("""{"type":"ping","requestId":"p1"}""", Encoding.UTF8, "application/json");
            using var pingResp = await http.SendAsync(pingReq);
            Assert.Equal(HttpStatusCode.OK, pingResp.StatusCode);
            var pingJson = await pingResp.Content.ReadAsStringAsync();
            Assert.Contains("pong", pingJson, StringComparison.OrdinalIgnoreCase);
        }

        using (var dlReq = new HttpRequestMessage(HttpMethod.Post, endpoint))
        {
            dlReq.Headers.TryAddWithoutValidation("Origin", "chrome-extension://abcdefghijklmnop");
            dlReq.Content = new StringContent(
                """{"type":"add_download","requestId":"d1","url":"https://cdn.example.org/release.zip","filename":"release.zip"}""",
                Encoding.UTF8,
                "application/json");
            using var dlResp = await http.SendAsync(dlReq);
            Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
            var dlJson = await dlResp.Content.ReadAsStringAsync();
            Assert.Contains("Prompting", dlJson, StringComparison.OrdinalIgnoreCase);
        }

        Assert.NotNull(intercepted);
        Assert.Equal("release.zip", intercepted!.Filename);
    }

    [Fact]
    public async Task HttpProtocolHandler_RecoversFromReadStallTimeout_And429RetryAfter()
    {
        var expectedPayload = new byte[1024];
        for (var i = 0; i < expectedPayload.Length; i++)
        {
            expectedPayload[i] = (byte)(i % 251);
        }

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var attemptCounter = 0;

        var serverTask = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (SocketException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                var hit = Interlocked.Increment(ref attemptCounter);
                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var reqBuf = new byte[2048];
                        _ = await stream.ReadAsync(reqBuf).ConfigureAwait(false);
                        var reqText = Encoding.ASCII.GetString(reqBuf);
                        var isHead = reqText.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase);

                        if (isHead)
                        {
                            var headResp =
                                "HTTP/1.1 200 OK\r\n" +
                                "Content-Length: 1024\r\n" +
                                "Accept-Ranges: bytes\r\n" +
                                "Connection: close\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(headResp)).ConfigureAwait(false);
                            return;
                        }

                        if (hit == 2)
                        {
                            // Attempt 1 on GET: send first 512 bytes, then stall silently > ReadTimeoutSeconds (1s)
                            var partialHeader =
                                "HTTP/1.1 206 Partial Content\r\n" +
                                "Content-Range: bytes 0-1023/1024\r\n" +
                                "Content-Length: 1024\r\n" +
                                "Connection: close\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(partialHeader)).ConfigureAwait(false);
                            await stream.WriteAsync(expectedPayload.AsMemory(0, 512)).ConfigureAwait(false);
                            await stream.FlushAsync().ConfigureAwait(false);
                            await Task.Delay(2500).ConfigureAwait(false);
                            return;
                        }

                        if (hit == 3)
                        {
                            // Attempt 2 on GET: respond with HTTP 429 + Retry-After: 1
                            var throttleResp =
                                "HTTP/1.1 429 Too Many Requests\r\n" +
                                "Retry-After: 1\r\n" +
                                "Content-Length: 0\r\n" +
                                "Connection: close\r\n\r\n";
                            await stream.WriteAsync(Encoding.ASCII.GetBytes(throttleResp)).ConfigureAwait(false);
                            return;
                        }

                        // Attempt 3 on GET: resume cleanly from byte 512 -> 1023
                        var resumeHeader =
                            "HTTP/1.1 206 Partial Content\r\n" +
                            "Content-Range: bytes 512-1023/1024\r\n" +
                            "Content-Length: 512\r\n" +
                            "Connection: close\r\n\r\n";
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(resumeHeader)).ConfigureAwait(false);
                        await stream.WriteAsync(expectedPayload.AsMemory(512, 512)).ConfigureAwait(false);
                        await stream.FlushAsync().ConfigureAwait(false);
                    }
                });
            }
        });

        using var handler = new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance);
        var url = $"http://127.0.0.1:{port}/stability.bin";
        var partPath = Path.Combine(_tempDir, "stability.bin.jdi.part");

        var probe = await handler.ProbeAsync(new DownloadRequest { Url = url, SaveDirectory = _tempDir }, CancellationToken.None);
        Assert.Equal(1024, probe.TotalBytes);
        Assert.True(probe.SupportsRanges);

        var item = new DownloadItem
        {
            Id = "stall-test-1",
            Url = url,
            OriginalUrl = url,
            Filename = "stability.bin",
            SaveDirectory = _tempDir,
            FinalPath = Path.Combine(_tempDir, "stability.bin"),
            TempPath = partPath,
            TotalBytes = 1024,
            SupportsRanges = true,
            MaxConnections = 1
        };

        var coordinator = new SegmentCoordinator();
        coordinator.InitializeSegments(SegmentCoordinator.CreateInitialChunks(item.Id, 1024, 1, supportsRanges: true));

        await using (var writer = new ZeroMergeFileWriter(partPath, 1024))
        {
            var context = new DownloadTaskContext(
                item: item,
                coordinator: coordinator,
                fileWriter: writer,
                bandwidthLimiter: new TokenBucketBandwidthLimiter(),
                effectiveMaxConnections: 1,
                bufferFlushSizeBytes: 65_536,
                maxRetries: 4,
                baseRetryDelayMs: 100,
                urlProvider: () => url,
                headersProvider: () => null,
                cookiesProvider: () => null,
                authProvider: () => null,
                proxyProvider: () => null,
                liveBytesCallback: _ => { },
                logCallback: (_, _) => Task.CompletedTask,
                readTimeoutSeconds: 1,
                autoReconnectOnNetworkDrop: true,
                lowImpactMode: false,
                isNetworkAvailableProvider: () => true);

            await handler.DownloadAsync(context, CancellationToken.None);
        }

        listener.Stop();
        await Task.WhenAny(serverTask, Task.Delay(500));

        Assert.True(coordinator.AreAllCompleted());
        var actualBytes = await File.ReadAllBytesAsync(partPath);
        Assert.Equal(expectedPayload, actualBytes);
        Assert.True(attemptCounter >= 4);
    }

    [Fact]
    public void EcoPowerService_LowImpactMode_ForcesEcoQoSAndCoalescesWrites()
    {
        var provider = new FakePowerProvider();
        var ecoQos = new FakeEcoQoS();
        var settings = new PortableSettings
        {
            DefaultMaxConnections = 16,
            BufferFlushSizeAcBytes = 1_048_576,
            LowImpactPerformanceMode = true
        };

        using var service = new EcoPowerService(provider, ecoQos, settings);
        service.SetActiveDownloadCount(2);

        Assert.True(ecoQos.IsEcoModeEnabled);
        var policy = service.GetEffectivePolicy(16);
        Assert.True(policy.PreferEcoQoS);
        Assert.True(policy.FlushBufferSizeBytes >= 2_097_152);
        Assert.InRange(policy.MaxConnectionsPerFile, 1, 8);
    }

    [Fact]
    public void SettingsViewModel_BlurStrength_AutoActivatesAcrylicAndAppliesWidgetVisibilityOnSave()
    {
        var store = new PortableSettingsStore(Path.Combine(_tempDir, "config.json"));
        var settings = new PortableSettings
        {
            DefaultDownloadDirectory = _tempDir,
            WindowBackdrop = "None",
            BackdropBlurStrength = 0,
            WindowOpacity = 1.0,
            EnableMiniWidget = false,
            EnableDropZone = false
        };

        using var themeManager = new ThemeManagerService();
        themeManager.ApplyAppearance(settings);
        using var clipboard = new FakeClipboard();
        var nav = new FakeNavigator();
        var eco = new FakeEco();

        using var vm = new SettingsViewModel(
            settings,
            store,
            new TokenBucketBandwidthLimiter(),
            themeManager,
            new FakeStartup(),
            clipboard,
            localizationService: new FakeLocalization(),
            windowNavigator: nav,
            ecoPowerService: eco);

        vm.BackdropBlurStrength = 65;

        Assert.Equal("Acrylic", vm.SelectedBackdrop);
        Assert.Equal(20, vm.WindowTransparencyPercent);

        vm.EnableMiniWidget = true;
        vm.EnableDropZone = true;
        vm.PromptOnBrowserDownload = false;
        vm.LowImpactPerformanceMode = true;
        vm.ReadTimeoutSeconds = 35;

        vm.SaveCommand.Execute(null);

        Assert.True(nav.MiniWidgetVisible);
        Assert.True(nav.DropZoneVisible);
        Assert.True(eco.RefreshCalled);
        Assert.Equal(65, settings.BackdropBlurStrength);
        Assert.False(settings.PromptOnBrowserDownload);
        Assert.True(settings.LowImpactPerformanceMode);
        Assert.Equal(35, settings.ReadTimeoutSeconds);
    }

    [Fact]
    public void MainViewModel_CollapsibleCategoriesAndMediaTorrentTabs_FilterCorrectly()
    {
        var engine = new FakeEngine();
        var nav = new FakeNavigator();
        var vm = new MainViewModel(
            engine,
            new FakeRepo(),
            new FakeQueueRepo(),
            new FakeEco(),
            new FakeClipboard(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir },
            nav,
            new FakeNotifications(),
            new MiniWidgetViewModel(engine, nav),
            uiDispatcher: static a => a(),
            localizationService: new FakeLocalization());

        vm.AllDownloads.Add(new DownloadRowViewModel(new DownloadItem
        {
            Id = "1",
            Filename = "movie.mp4",
            Category = "Video",
            Protocol = DownloadProtocol.Media,
            Status = DownloadStatus.Completed
        }));
        vm.AllDownloads.Add(new DownloadRowViewModel(new DownloadItem
        {
            Id = "2",
            Filename = "distro.iso",
            Category = "Torrents",
            Protocol = DownloadProtocol.Torrent,
            Status = DownloadStatus.Downloading
        }));
        vm.AllDownloads.Add(new DownloadRowViewModel(new DownloadItem
        {
            Id = "3",
            Filename = "installer.exe",
            Category = "Programs",
            Protocol = DownloadProtocol.Http,
            Status = DownloadStatus.Paused
        }));
        vm.ApplyFilters();

        Assert.True(vm.IsCategoriesExpanded);
        vm.IsCategoriesExpanded = false;
        Assert.False(vm.IsCategoriesExpanded);

        Assert.Equal(1, vm.MediaFilterOptions.Single().Count);
        Assert.Equal(1, vm.TorrentFilterOptions.Single().Count);

        vm.SelectedMediaOption = vm.MediaFilterOptions[0];
        var mediaRow = Assert.Single(vm.FilteredDownloads);
        Assert.Equal("1", mediaRow.Id);

        vm.SelectedTorrentOption = vm.TorrentFilterOptions[0];
        var torrentRow = Assert.Single(vm.FilteredDownloads);
        Assert.Equal("2", torrentRow.Id);
        Assert.Null(vm.SelectedMediaOption);

        vm.SelectedStatusOption = vm.StatusFilterOptions.First(static o => o.Key == "Paused");
        var pausedRow = Assert.Single(vm.FilteredDownloads);
        Assert.Equal("3", pausedRow.Id);
        Assert.Equal("All", vm.SelectedProtocolFilter);

        vm.Dispose();
    }

    [Fact]
    public async Task MainViewModel_PreservesSelectedQueueFilterAcrossLoad_AndSyncsActiveRowsLive()
    {
        var repo = new InMemoryListRepo();
        await repo.UpsertAsync(new DownloadItem
        {
            Id = "d-queued",
            Filename = "first.zip",
            Category = "Archives",
            QueueId = "main",
            Protocol = DownloadProtocol.Http,
            Status = DownloadStatus.Downloading
        });

        var engine = new FakeEngine();
        var nav = new FakeNavigator();
        var vm = new MainViewModel(
            engine,
            repo,
            new FakeQueueRepo(),
            new FakeEco(),
            new FakeClipboard(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir },
            nav,
            new FakeNotifications(),
            new MiniWidgetViewModel(engine, nav),
            uiDispatcher: static a => a(),
            localizationService: new FakeLocalization());

        // Simulate WPF ComboBox pushing null into SelectedQueueFilter when Queues.Clear() fires
        vm.Queues.CollectionChanged += (_, _) =>
        {
            if (vm.Queues.Count == 0)
            {
                vm.SelectedQueueFilter = null!;
            }
        };

        await vm.LoadAsync();

        Assert.Equal("All", vm.SelectedQueueFilter);
        var loadedRow = Assert.Single(vm.FilteredDownloads);
        Assert.Equal("d-queued", loadedRow.Id);

        // Even if SelectedQueueFilter is explicitly set to null/whitespace, rows must still display
        vm.SelectedQueueFilter = null!;
        Assert.Single(vm.FilteredDownloads);

        // Switching filter to Downloading and receiving a brand new active download externally via snapshot syncs it live
        vm.SelectedStatusFilter = "Downloading";
        await repo.UpsertAsync(new DownloadItem
        {
            Id = "d-new",
            Filename = "second.iso",
            Category = "Programs",
            QueueId = "main",
            Protocol = DownloadProtocol.Http,
            Status = DownloadStatus.Queued
        });

        vm.ApplySnapshotOnUi(new EngineSnapshot(
            1,
            2_500_000,
            [
                new DownloadProgressSnapshot(
                    "d-new",
                    "second.iso",
                    DownloadStatus.Downloading,
                    10_000_000,
                    2_500_000,
                    2_500_000,
                    TimeSpan.FromSeconds(3),
                    8,
                    0,
                    [])
            ]));

        // Give fire-and-forget SyncNonActiveRowsFromRepositoryAsync a moment to insert the missing row
        await Task.Delay(100);
        Assert.Contains(vm.FilteredDownloads, r => r.Id == "d-new");

        vm.Dispose();
    }

    [Fact]
    public async Task HttpProtocolHandler_ResolvesRealFilenameFromContentDispositionAndMimeType_OnGenericDownloadUrl()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var mode = 0; // 0 = HEAD omits Content-Disposition, GET Range provides filename*; 1 = GET provides only Content-Type

        var serverTask = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try
                {
                    client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (Exception)
                {
                    break;
                }

                _ = Task.Run(async () =>
                {
                    using (client)
                    await using (var stream = client.GetStream())
                    {
                        var buf = new byte[2048];
                        var read = await stream.ReadAsync(buf).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            return;
                        }

                        var req = Encoding.ASCII.GetString(buf, 0, read);
                        var isHead = req.StartsWith("HEAD ", StringComparison.OrdinalIgnoreCase);

                        string resp;
                        if (isHead)
                        {
                            resp =
                                "HTTP/1.1 200 OK\r\n" +
                                "Content-Length: 97630528\r\n" +
                                "Content-Type: video/mp4\r\n" +
                                "Accept-Ranges: bytes\r\n" +
                                "Connection: close\r\n\r\n";
                        }
                        else if (Volatile.Read(ref mode) == 0)
                        {
                            resp =
                                "HTTP/1.1 206 Partial Content\r\n" +
                                "Content-Disposition: attachment; filename*=UTF-8''Demo%20Video.mp4\r\n" +
                                "Content-Type: video/mp4\r\n" +
                                "Content-Range: bytes 0-0/97630528\r\n" +
                                "Content-Length: 1\r\n" +
                                "Connection: close\r\n\r\na";
                        }
                        else
                        {
                            resp =
                                "HTTP/1.1 206 Partial Content\r\n" +
                                "Content-Type: video/mp4\r\n" +
                                "Content-Range: bytes 0-0/97630528\r\n" +
                                "Content-Length: 1\r\n" +
                                "Connection: close\r\n\r\na";
                        }

                        await stream.WriteAsync(Encoding.ASCII.GetBytes(resp)).ConfigureAwait(false);
                        await stream.FlushAsync().ConfigureAwait(false);
                    }
                });
            }
        });

        using var handler = new HttpProtocolHandler(NullLogger<HttpProtocolHandler>.Instance);
        var url = $"http://127.0.0.1:{port}/download?id=12345&export=download";

        // Case 1: explicitFilename = "download" or "download.mp4" (generic stem) STILL resolves "Demo Video.mp4" from GET Range
        var probeWithCd = await handler.ProbeAsync(
            new DownloadRequest { Url = url, SaveDirectory = _tempDir, Filename = "download.mp4" },
            CancellationToken.None);
        Assert.Equal("Demo Video.mp4", probeWithCd.SuggestedFilename);
        Assert.Equal(97_630_528, probeWithCd.TotalBytes);

        // Case 2: server omits Content-Disposition completely -> MIME type appends .mp4 so file is playable
        Interlocked.Exchange(ref mode, 1);
        var probeMimeFallback = await handler.ProbeAsync(
            new DownloadRequest { Url = url, SaveDirectory = _tempDir, Filename = "download" },
            CancellationToken.None);
        Assert.Equal("download.mp4", probeMimeFallback.SuggestedFilename);

        listener.Stop();
        await Task.WhenAny(serverTask, Task.Delay(500));
    }

    [Fact]
    public async Task SecurityHardening_BlocksPathTraversalAndXssInWebUiAndYtDlpArguments()
    {
        // 1. Generic stem detection covers download.mp4, videoplayback.mp4, etc.
        Assert.True(HttpProtocolHandler.IsGenericOrExtensionlessName("download.mp4"));
        Assert.True(HttpProtocolHandler.IsGenericOrExtensionlessName("videoplayback.webm"));
        Assert.False(HttpProtocolHandler.IsGenericOrExtensionlessName("My_Original_Movie.mp4"));

        // 2. DownloadEngine.EnqueueAsync blocks path traversal filenames
        var repo = new InMemoryListRepo();
        await using var engine = new DownloadEngine(
            repo,
            [new FakeProbeHandler(1024, "safe.bin")],
            new TokenBucketBandwidthLimiter(),
            new HashVerifier(),
            new PortableSettings { DefaultDownloadDirectory = _tempDir },
            NullLogger<DownloadEngine>.Instance);

        var item = await engine.EnqueueAsync(new DownloadRequest
        {
            Url = "https://example.org/files/test.bin",
            SaveDirectory = _tempDir,
            Filename = "..\\..\\Windows\\System32\\evil.exe",
            AutoStart = false
        });

        var fullSaveDir = Path.GetFullPath(_tempDir);
        Assert.StartsWith(fullSaveDir, Path.GetFullPath(item.FinalPath), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("evil.exe", item.Filename);

        // 3. WebUiHtml does not interpolate untrusted filename into innerHTML
        var repoRoot = FindRepoRoot();
        var webUiPath = Path.Combine(repoRoot, "src", "JustDownIt.WebApi", "WebUiHtml.cs");
        var webUiCode = await File.ReadAllTextAsync(webUiPath);
        Assert.DoesNotContain("list.innerHTML =", webUiCode, StringComparison.Ordinal);
        Assert.Contains("titleEl.textContent", webUiCode, StringComparison.Ordinal);

        // 4. YtDlpMediaEngine rejects non-HTTP schemes and unsupported audio format injection
        var mediaEngine = new JustDownIt.Core.Media.YtDlpMediaEngine(repo);
        Assert.Throws<ArgumentException>(() => mediaEngine.BuildDownloadArguments(new MediaDownloadRequest(
            Url: "file:///C:/Windows/win.ini",
            SaveDirectory: _tempDir)));
        Assert.Throws<ArgumentException>(() => mediaEngine.BuildDownloadArguments(new MediaDownloadRequest(
            Url: "https://example.com/watch?v=1",
            SaveDirectory: _tempDir,
            AudioExtractFormat: "mp3 --exec calc.exe")));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JustDownIt.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate JustDownIt.sln.");
    }

    private sealed class FakeEngine : IDownloadEngine
    {
        public List<DownloadRequest> EnqueuedRequests { get; } = [];
        public event EventHandler<EngineSnapshot>? SnapshotUpdated
        {
            add { }
            remove { }
        }
        public bool IsIdleTimerRunning => false;
        public Task InitializeAsync(CancellationToken ct = default) => Task.CompletedTask;
        public Task<DownloadItem> EnqueueAsync(DownloadRequest request, CancellationToken ct = default)
        {
            EnqueuedRequests.Add(request);
            return Task.FromResult(new DownloadItem
            {
                Id = Guid.NewGuid().ToString("N"),
                Url = request.Url,
                Filename = request.Filename ?? "file.bin",
                SaveDirectory = request.SaveDirectory,
                Category = request.Category ?? "General"
            });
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

    private sealed class FakeProbeHandler : IDownloadProtocolHandler
    {
        private readonly long _size;
        private readonly string _suggestedName;

        public FakeProbeHandler(long size, string suggestedName)
        {
            _size = size;
            _suggestedName = suggestedName;
        }

        public DownloadProtocol Protocol => DownloadProtocol.Http;
        public bool CanHandle(Uri uri) => uri.Scheme is "http" or "https";
        public Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct) =>
            Task.FromResult(new ProbeResult(
                TotalBytes: _size,
                SupportsRanges: true,
                SuggestedFilename: _suggestedName,
                ETag: null,
                LastModified: null,
                MimeType: "application/octet-stream",
                FinalUrl: request.Url,
                NegotiatedHttpVersion: "2.0"));
        public Task DownloadAsync(DownloadTaskContext context, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeCategorizer : ICategorizationService
    {
        private readonly string _baseDir;
        public FakeCategorizer(string baseDir) => _baseDir = baseDir;
        public Task<CategorizationResult> ResolveAsync(string filename, Uri url, string defaultDownloadDirectory, CancellationToken ct = default) =>
            Task.FromResult(new CategorizationResult("Programs", Path.Combine(_baseDir, "Programs"), null));
    }

    private sealed class FakePowerProvider : ISystemPowerStatusProvider
    {
        public event EventHandler? PowerModeChanged
        {
            add { }
            remove { }
        }
        public SystemPowerSnapshot GetPowerStatus() => new(true, false, 100, true);
        public void Dispose() { }
    }

    private sealed class FakeEcoQoS : IEcoQoSController
    {
        public bool IsSupported => true;
        public bool IsEcoModeEnabled { get; private set; }
        public bool SetEcoMode(bool enable)
        {
            IsEcoModeEnabled = enable;
            return true;
        }
    }

    private sealed class FakeEco : IEcoPowerService
    {
        public bool RefreshCalled { get; private set; }
        public PowerProfile CurrentProfile => PowerProfile.AcPower;
        public EcoPolicy CurrentPolicy => new(PowerProfile.AcPower, 8, 1_048_576, 300, true, false);
        public bool IsBackgroundMode => false;
        public int ActiveDownloadCount => 0;
        public event EventHandler<EcoPolicy>? PolicyChanged
        {
            add { }
            remove { }
        }
        public EcoPolicy GetEffectivePolicy(int requestedConnections) => CurrentPolicy;
        public void SetActiveDownloadCount(int activeCount) { }
        public void SetBackgroundMode(bool isBackground) { }
        public void RefreshPowerStatus() => RefreshCalled = true;
        public void Dispose() { }
    }

    private sealed class FakeClipboard : IClipboardMonitorService
    {
        public bool IsMonitoring { get; private set; }
        public event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected
        {
            add { }
            remove { }
        }
        public void Start() => IsMonitoring = true;
        public void Stop() => IsMonitoring = false;
        public void Dispose() { }
    }

    private sealed class FakeStartup : IStartupRegistryService
    {
        public bool IsEnabled() => false;
        public void SetEnabled(bool enable, string executablePath) { }
    }

    private sealed class FakeNavigator : IWindowNavigator
    {
        public bool MiniWidgetVisible { get; private set; }
        public bool DropZoneVisible { get; private set; }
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
        public void SetMiniWidgetVisible(bool visible) => MiniWidgetVisible = visible;
        public void SetDropZoneVisible(bool visible) => DropZoneVisible = visible;
        public void CloseAuxiliaryWindows() { }
        public void RequestExitApplication() { }
        public void OpenFile(string filePath) { }
        public void OpenContainingFolder(string filePath) { }
    }

    private sealed class FakeRepo : IDownloadRepository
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

    private sealed class FakeQueueRepo : IQueueRepository
    {
        public Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadQueue>>([]);
        public Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string queueId, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class FakeNotifications : INotificationService
    {
        public void ShowDownloadCompleted(string filename, string finalPath) { }
        public void ShowDownloadFailed(string filename, string errorMessage) { }
    }

    private sealed class FakeLocalization : ILocalizationService
    {
        public string CurrentLanguageCode { get; private set; } = "en";
        public string EffectiveLanguage => "en";
        public CultureInfo Culture => CultureInfo.GetCultureInfo("en-US");
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged { add { } remove { } }
        public event EventHandler? LanguageChanged { add { } remove { } }
        public string this[string key] => Get(key);
        public string Get(string key) => LocalizationManager.EnglishStrings.TryGetValue(key, out var val) ? val : key;
        public string Format(string key, params object[] args) => string.Format(Culture, Get(key), args);
        public void SetLanguage(string? languageCode) => CurrentLanguageCode = string.IsNullOrWhiteSpace(languageCode) ? "en" : languageCode;
    }

    private sealed class InMemoryListRepo : IDownloadRepository
    {
        private readonly List<DownloadItem> _items = [];

        public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default) =>
            Task.FromResult(_items.FirstOrDefault(i => i.Id == id));

        public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DownloadItem>>(_items.ToList());

        public Task UpsertAsync(DownloadItem item, CancellationToken ct = default)
        {
            var idx = _items.FindIndex(i => i.Id == item.Id);
            if (idx >= 0) _items[idx] = item;
            else _items.Add(item);
            return Task.CompletedTask;
        }

        public Task UpdateProgressAsync(string downloadId, long downloadedBytes, DownloadStatus status, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string downloadId, CancellationToken ct = default) => Task.CompletedTask;
        public Task SaveChunksAsync(string downloadId, IReadOnlyList<DownloadChunk> chunks, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadChunk>>([]);
        public Task AppendLogAsync(string downloadId, string level, string message, CancellationToken ct = default) => Task.CompletedTask;
        public Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(string downloadId, int limit = 200, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DownloadLogEntry>>([]);
    }
}
