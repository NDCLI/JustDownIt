using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Ipc;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Desktop.Services;

public sealed class BrowserDownloadInterceptedEventArgs : EventArgs
{
    public BrowserDownloadInterceptedEventArgs(
        string url,
        string filename,
        string saveDirectory,
        string category,
        long reportedFileSize,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        string? mimeType)
    {
        Url = url;
        Filename = filename;
        SaveDirectory = saveDirectory;
        Category = category;
        ReportedFileSize = reportedFileSize;
        Headers = headers;
        Cookies = cookies;
        MimeType = mimeType;
    }

    public string Url { get; }
    public string Filename { get; }
    public string SaveDirectory { get; }
    public string Category { get; }
    public long ReportedFileSize { get; }
    public IReadOnlyDictionary<string, string>? Headers { get; }
    public string? Cookies { get; }
    public string? MimeType { get; }
}

public interface INamedPipeIpcServer : IAsyncDisposable
{
    bool IsRunning { get; }
    event EventHandler<SniffedMediaIpcPayload>? MediaSniffed;
    event EventHandler<BrowserDownloadInterceptedEventArgs>? DownloadIntercepted;
    void Start();
    Task StopAsync();
}

public sealed class NamedPipeIpcServer : INamedPipeIpcServer
{
    public const string DefaultPipeName = "JustDownItPipe";

    private static readonly string[] DefaultMonitoredExtensions =
    [
        ".zip", ".rar", ".7z", ".tar", ".gz", ".iso", ".exe", ".msi",
        ".mp4", ".mkv", ".webm", ".mp3", ".flac", ".m4a", ".pdf"
    ];

    private readonly string _pipeName;
    private readonly IDownloadEngine _engine;
    private readonly ICategorizationService _categorizer;
    private readonly PortableSettings _settings;
    private readonly ILogger<NamedPipeIpcServer> _logger;
    private readonly object _sync = new();

    private CancellationTokenSource? _cts;
    private Task? _acceptLoopTask;

    public NamedPipeIpcServer(
        IDownloadEngine engine,
        ICategorizationService categorizer,
        PortableSettings settings,
        ILogger<NamedPipeIpcServer> logger,
        string pipeName = DefaultPipeName)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _categorizer = categorizer ?? throw new ArgumentNullException(nameof(categorizer));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
    }

    public event EventHandler<SniffedMediaIpcPayload>? MediaSniffed;
    public event EventHandler<BrowserDownloadInterceptedEventArgs>? DownloadIntercepted;

    public bool IsRunning
    {
        get
        {
            lock (_sync)
            {
                return _acceptLoopTask is not null && !_acceptLoopTask.IsCompleted;
            }
        }
    }

    public void Start()
    {
        lock (_sync)
        {
            if (_acceptLoopTask is not null && !_acceptLoopTask.IsCompleted)
            {
                return;
            }

            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _acceptLoopTask = Task.Run(() => AcceptLoopAsync(ct), CancellationToken.None);
        }
    }

    public async Task StopAsync()
    {
        CancellationTokenSource? cts;
        Task? loopTask;
        lock (_sync)
        {
            cts = _cts;
            loopTask = _acceptLoopTask;
            _cts = null;
            _acceptLoopTask = null;
        }

        if (cts is not null)
        {
            await cts.CancelAsync().ConfigureAwait(false);
            if (loopTask is not null)
            {
                try
                {
                    await loopTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected on shutdown.
                }
            }

            cts.Dispose();
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            try
            {
                server = CreateSecuredPipeServer();
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                var connectedPipe = server;
                server = null;
                _ = Task.Run(() => HandleClientAsync(connectedPipe, ct), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }

                break;
            }
            catch (Exception ex)
            {
                if (server is not null)
                {
                    await server.DisposeAsync().ConfigureAwait(false);
                }

                if (_logger.IsEnabled(LogLevel.Warning))
                {
                    _logger.LogWarning(ex, "NamedPipe accept loop transient failure.");
                }

                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                var requestJson = await IpcMessageFraming.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestJson))
                {
                    return;
                }

                var responseJson = await ProcessMessageAsync(requestJson, ct).ConfigureAwait(false);
                await IpcMessageFraming.WriteFrameAsync(pipe, responseJson, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Clean shutdown.
            }
            catch (Exception ex)
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "NamedPipe client handling error.");
                }
            }
        }
    }

    internal async Task<string> ProcessMessageAsync(string requestJson, CancellationToken ct)
    {
        IpcEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<IpcEnvelope>(requestJson);
        }
        catch (JsonException ex)
        {
            return JsonSerializer.Serialize(new IpcAckPayload("error", null, false, Message: ex.Message));
        }

        if (envelope is null || string.IsNullOrWhiteSpace(envelope.Type))
        {
            return JsonSerializer.Serialize(new IpcAckPayload("error", envelope?.RequestId, false, Message: "Missing message type."));
        }

        switch (envelope.Type)
        {
            case "ping":
                return JsonSerializer.Serialize(new
                {
                    type = "pong",
                    requestId = envelope.RequestId,
                    version = "0.1.0"
                });

            case "get_config":
                return JsonSerializer.Serialize(new BrowserConfigSyncPayload(
                    Type: "config_sync",
                    RequestId: envelope.RequestId,
                    InterceptEnabled: true,
                    MinFileSizeBytes: 5_242_880,
                    MonitoredExtensions: DefaultMonitoredExtensions));

            case "add_download":
                if (string.IsNullOrWhiteSpace(envelope.Url) || !Uri.TryCreate(envelope.Url, UriKind.Absolute, out var uri))
                {
                    return JsonSerializer.Serialize(new IpcAckPayload("error", envelope.RequestId, false, Message: "Invalid download URL."));
                }

                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (envelope.Headers is not null)
                {
                    foreach (var (k, v) in envelope.Headers)
                    {
                        headers[k] = v;
                    }
                }

                if (!string.IsNullOrWhiteSpace(envelope.UserAgent))
                {
                    headers["User-Agent"] = envelope.UserAgent;
                }

                if (!string.IsNullOrWhiteSpace(envelope.Referer))
                {
                    headers["Referer"] = envelope.Referer;
                }

                var fileName = !string.IsNullOrWhiteSpace(envelope.Filename)
                    ? envelope.Filename
                    : Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
                if (string.IsNullOrWhiteSpace(fileName))
                {
                    fileName = "download.bin";
                }

                var cat = await _categorizer.ResolveAsync(fileName, uri, _settings.DefaultDownloadDirectory, ct)
                    .ConfigureAwait(false);

                if (_settings.PromptOnBrowserDownload && DownloadIntercepted is not null)
                {
                    DownloadIntercepted.Invoke(
                        this,
                        new BrowserDownloadInterceptedEventArgs(
                            url: uri.AbsoluteUri,
                            filename: fileName,
                            saveDirectory: cat.TargetDirectory,
                            category: cat.CategoryName,
                            reportedFileSize: envelope.FileSize ?? -1,
                            headers: headers.Count > 0 ? headers : null,
                            cookies: envelope.Cookies,
                            mimeType: envelope.MimeType));

                    return JsonSerializer.Serialize(new IpcAckPayload(
                        "ack",
                        envelope.RequestId,
                        true,
                        Message: "Prompting user confirmation."));
                }

                var item = await _engine.EnqueueAsync(new DownloadRequest
                {
                    Url = uri.AbsoluteUri,
                    SaveDirectory = cat.TargetDirectory,
                    Filename = fileName,
                    Category = cat.CategoryName,
                    MaxConnections = _settings.DefaultMaxConnections,
                    Headers = headers.Count > 0 ? headers : null,
                    Cookies = envelope.Cookies,
                    AutoStart = true
                }, ct).ConfigureAwait(false);

                return JsonSerializer.Serialize(new IpcAckPayload("ack", envelope.RequestId, true, DownloadId: item.Id));

            case "sniffed_media":
                if (string.IsNullOrWhiteSpace(envelope.StreamUrl))
                {
                    return JsonSerializer.Serialize(new IpcAckPayload("error", envelope.RequestId, false, Message: "Missing streamUrl."));
                }

                MediaSniffed?.Invoke(this, new SniffedMediaIpcPayload(
                    envelope.PageUrl ?? string.Empty,
                    envelope.PageTitle ?? string.Empty,
                    envelope.StreamUrl,
                    envelope.StreamType ?? "stream",
                    envelope.Headers));

                return JsonSerializer.Serialize(new IpcAckPayload("ack", envelope.RequestId, true));

            default:
                return JsonSerializer.Serialize(new IpcAckPayload("error", envelope.RequestId, false, Message: $"Unknown type '{envelope.Type}'."));
        }
    }

    private NamedPipeServerStream CreateSecuredPipeServer()
    {
        if (OperatingSystem.IsWindows())
        {
            var identity = WindowsIdentity.GetCurrent().User;
            if (identity is not null)
            {
                var security = new PipeSecurity();
                security.AddAccessRule(new PipeAccessRule(
                    identity,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));

                return NamedPipeServerStreamAcl.Create(
                    _pipeName,
                    PipeDirection.InOut,
                    maxNumberOfServerInstances: 4,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 65_536,
                    outBufferSize: 65_536,
                    security);
            }
        }

        return new NamedPipeServerStream(
            _pipeName,
            PipeDirection.InOut,
            maxNumberOfServerInstances: 4,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
