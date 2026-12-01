using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Text;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Protocols;

/// <summary>
/// Multi-segment HTTP/1.1, HTTP/2, and HTTP/3 (QUIC with silent Win10 fallback) downloader
/// supporting Range probing, Work-Stealing, proxies, cookies, custom headers, auth, and backoff retry.
/// </summary>
public sealed class HttpProtocolHandler : IDownloadProtocolHandler, IDisposable
{
    private const int NetworkReadBufferSize = 65_536; // 64 KB
    private readonly ConcurrentDictionary<string, byte> _http3DisabledHosts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ILogger<HttpProtocolHandler> _logger;
    private readonly HttpClient _directClient;

    public HttpProtocolHandler(ILogger<HttpProtocolHandler> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _directClient = CreateHttpClient(proxy: null);
    }

    public DownloadProtocol Protocol => DownloadProtocol.Http;

    public bool CanHandle(Uri uri) =>
        uri is not null &&
        (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase));

    public async Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var uri = new Uri(request.Url, UriKind.Absolute);
        HttpClient? proxyClient = null;
        var client = GetClient(request.Proxy, out proxyClient);

        try
        {
            using var headResponse = await SendWithHttp3FallbackAsync(
                client,
                () => CreateRequest(HttpMethod.Head, uri, request.Headers, request.Cookies, request.Auth),
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);

            if (headResponse.IsSuccessStatusCode &&
                headResponse.Content.Headers.ContentLength is long headLength &&
                headLength >= 0)
            {
                var acceptsRanges = headResponse.Headers.AcceptRanges.Any(
                    static r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase));

                var suggestedName = ResolveFilename(headResponse, uri, request.Filename);
                var finalUrl = headResponse.RequestMessage?.RequestUri?.AbsoluteUri ?? request.Url;

                return new ProbeResult(
                    TotalBytes: headLength,
                    SupportsRanges: acceptsRanges && headLength > 0,
                    SuggestedFilename: suggestedName,
                    ETag: headResponse.Headers.ETag?.Tag,
                    LastModified: headResponse.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture),
                    MimeType: headResponse.Content.Headers.ContentType?.MediaType,
                    FinalUrl: finalUrl,
                    NegotiatedHttpVersion: headResponse.Version.ToString());
            }

            // Fallback probe using GET Range: bytes=0-0 (handles servers rejecting HEAD or omitting Content-Length).
            using var rangeResponse = await SendWithHttp3FallbackAsync(
                client,
                () =>
                {
                    var req = CreateRequest(HttpMethod.Get, uri, request.Headers, request.Cookies, request.Auth);
                    req.Headers.Range = new RangeHeaderValue(0, 0);
                    return req;
                },
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);

            rangeResponse.EnsureSuccessStatusCode();

            long totalBytes = -1;
            var supportsRanges = false;

            if (rangeResponse.StatusCode == HttpStatusCode.PartialContent)
            {
                supportsRanges = true;
                totalBytes = rangeResponse.Content.Headers.ContentRange?.Length ?? -1;
            }
            else if (rangeResponse.Content.Headers.ContentLength is long fullLen)
            {
                totalBytes = fullLen;
                supportsRanges = rangeResponse.Headers.AcceptRanges.Any(
                    static r => string.Equals(r, "bytes", StringComparison.OrdinalIgnoreCase)) && fullLen > 0;
            }

            var name = ResolveFilename(rangeResponse, uri, request.Filename);
            var effectiveUrl = rangeResponse.RequestMessage?.RequestUri?.AbsoluteUri ?? request.Url;

            return new ProbeResult(
                TotalBytes: totalBytes,
                SupportsRanges: supportsRanges && totalBytes > 0,
                SuggestedFilename: name,
                ETag: rangeResponse.Headers.ETag?.Tag,
                LastModified: rangeResponse.Content.Headers.LastModified?.ToString("R", CultureInfo.InvariantCulture),
                MimeType: rangeResponse.Content.Headers.ContentType?.MediaType,
                FinalUrl: effectiveUrl,
                NegotiatedHttpVersion: rangeResponse.Version.ToString());
        }
        finally
        {
            proxyClient?.Dispose();
        }
    }

    public async Task DownloadAsync(DownloadTaskContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        HttpClient? proxyClient = null;
        var client = GetClient(context.GetProxy(), out proxyClient);

        try
        {
            var workerCount = context.Item.SupportsRanges ? context.EffectiveMaxConnections : 1;
            var workers = new Task[workerCount];

            for (var i = 0; i < workerCount; i++)
            {
                var workerId = i;
                workers[i] = RunWorkerAsync(workerId, client, context, ct);
            }

            await Task.WhenAll(workers).ConfigureAwait(false);
        }
        finally
        {
            proxyClient?.Dispose();
        }
    }

    private async Task RunWorkerAsync(
        int workerId,
        HttpClient client,
        DownloadTaskContext context,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (!context.Coordinator.TryAcquireNextSegment(out var lease) &&
                !context.Coordinator.TryStealWork(out lease))
            {
                return;
            }

            if (lease is null)
            {
                return;
            }

            await DownloadSegmentWithRetriesAsync(workerId, lease, client, context, ct).ConfigureAwait(false);
        }
    }

    private async Task DownloadSegmentWithRetriesAsync(
        int workerId,
        SegmentLease lease,
        HttpClient client,
        DownloadTaskContext context,
        CancellationToken ct)
    {
        var attempt = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await ExecuteSingleSegmentAttemptAsync(workerId, lease, client, context, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (NonRetryableHttpException ex)
            {
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);
                context.Coordinator.MarkFailed(lease.ChunkIndex);
                await context.LogAsync("Error", $"Worker {workerId} chunk {lease.ChunkIndex} fatal HTTP {(int)ex.StatusCode}: {ex.Message}")
                    .ConfigureAwait(false);
                throw;
            }
            catch (RetryableHttpException ex) when (attempt < context.MaxRetries)
            {
                attempt++;
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);

                var delayMs = ex.RetryAfter is { } retryAfter
                    ? Math.Clamp((int)retryAfter.TotalMilliseconds, 500, 60_000)
                    : ComputeBackoffDelayMs(context.BaseRetryDelayMs, attempt);

                await context.LogAsync(
                    "Warning",
                    $"Worker {workerId} chunk {lease.ChunkIndex} HTTP {(int)ex.StatusCode}; retrying in {delayMs} ms (attempt {attempt}/{context.MaxRetries}).")
                    .ConfigureAwait(false);

                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (context.AutoReconnectOnNetworkDrop && !context.IsNetworkAvailable() && attempt < context.MaxRetries + 3)
            {
                attempt++;
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);

                await context.LogAsync(
                    "Warning",
                    $"Worker {workerId} chunk {lease.ChunkIndex} network lost ({ex.Message}); waiting for connectivity...")
                    .ConfigureAwait(false);

                await WaitForNetworkConnectivityAsync(context, ct).ConfigureAwait(false);
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (attempt < context.MaxRetries)
            {
                attempt++;
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);

                var delayMs = ComputeBackoffDelayMs(context.BaseRetryDelayMs, attempt);

                await context.LogAsync(
                    "Warning",
                    $"Worker {workerId} chunk {lease.ChunkIndex} transient error ({ex.Message}); retrying in {delayMs} ms (attempt {attempt}/{context.MaxRetries}).")
                    .ConfigureAwait(false);

                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);
                context.Coordinator.MarkFailed(lease.ChunkIndex);
                await context.LogAsync(
                    "Error",
                    $"Worker {workerId} chunk {lease.ChunkIndex} failed after {context.MaxRetries} retries: {ex.Message}")
                    .ConfigureAwait(false);
                throw;
            }
        }
    }

    private static int ComputeBackoffDelayMs(int baseRetryDelayMs, int attempt) =>
        Math.Min(30_000, (baseRetryDelayMs * (1 << Math.Min(attempt - 1, 8))) + Random.Shared.Next(25, 200));

    private static async Task WaitForNetworkConnectivityAsync(DownloadTaskContext context, CancellationToken ct)
    {
        if (context.IsNetworkAvailable())
        {
            return;
        }

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args)
        {
            if (args.IsAvailable || context.IsNetworkAvailable())
            {
                tcs.TrySetResult(true);
            }
        }

        NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;
        try
        {
            using var maxWaitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            maxWaitCts.CancelAfter(TimeSpan.FromMinutes(5));

            while (!context.IsNetworkAvailable() && !maxWaitCts.IsCancellationRequested)
            {
                var delayTask = Task.Delay(1500, maxWaitCts.Token);
                await Task.WhenAny(tcs.Task, delayTask).ConfigureAwait(false);
                if (tcs.Task.IsCompleted)
                {
                    break;
                }
            }

            ct.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Max wait elapsed; return to retry loop which will fail or re-attempt cleanly.
        }
        finally
        {
            NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
        }
    }

    private async Task ExecuteSingleSegmentAttemptAsync(
        int workerId,
        SegmentLease lease,
        HttpClient client,
        DownloadTaskContext context,
        CancellationToken ct)
    {
        if (!context.Coordinator.TryGetCurrentRange(lease.ChunkIndex, out var startFrom, out var rangeEnd))
        {
            return;
        }

        if (rangeEnd >= 0 && startFrom > rangeEnd)
        {
            context.Coordinator.MarkCompleted(lease.ChunkIndex);
            return;
        }

        var uri = new Uri(context.GetCurrentUrl(), UriKind.Absolute);

        using var response = await SendWithHttp3FallbackAsync(
            client,
            () =>
            {
                var req = CreateRequest(
                    HttpMethod.Get,
                    uri,
                    context.GetHeaders(),
                    context.GetCookies(),
                    context.GetAuth());

                if (context.Item.SupportsRanges && rangeEnd >= 0)
                {
                    req.Headers.Range = new RangeHeaderValue(startFrom, rangeEnd);
                }

                return req;
            },
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Gone or HttpStatusCode.NotFound)
        {
            throw new NonRetryableHttpException(
                response.StatusCode,
                $"Server returned {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }

        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            TimeSpan? retryAfter = null;
            if (response.Headers.RetryAfter?.Delta is { } delta)
            {
                retryAfter = delta;
            }
            else if (response.Headers.RetryAfter?.Date is { } date)
            {
                var diff = date - DateTimeOffset.UtcNow;
                if (diff > TimeSpan.Zero)
                {
                    retryAfter = diff;
                }
            }

            throw new RetryableHttpException(
                response.StatusCode,
                retryAfter,
                $"Server returned {(int)response.StatusCode} ({response.ReasonPhrase}).");
        }

        response.EnsureSuccessStatusCode();

        if (context.Item.SupportsRanges &&
            startFrom > 0 &&
            response.StatusCode != HttpStatusCode.PartialContent)
        {
            throw new InvalidOperationException("Server ignored Range header on resumed segment.");
        }

        await using var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var bufferedWriter = context.FileWriter.CreateBufferedWriter(
            context.BufferFlushSizeBytes,
            newCommittedOffset => context.Coordinator.MarkFlushed(lease.ChunkIndex, newCommittedOffset));

        var readBuffer = ArrayPool<byte>.Shared.Rent(NetworkReadBufferSize);
        var stallTimeout = TimeSpan.FromSeconds(context.ReadTimeoutSeconds);
        var rearmIntervalMs = Math.Clamp((long)(stallTimeout.TotalMilliseconds / 4.0), 200L, 1_500L);
        var nextRearmTick = 0L;
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        try
        {
            while (true)
            {
                var nowTick = Environment.TickCount64;
                if (nowTick >= nextRearmTick)
                {
                    readCts.CancelAfter(stallTimeout);
                    nextRearmTick = nowTick + rearmIntervalMs;
                }

                var read = await networkStream.ReadAsync(readBuffer.AsMemory(0, NetworkReadBufferSize), readCts.Token)
                    .ConfigureAwait(false);

                if (read <= 0)
                {
                    break;
                }

                if (!context.Coordinator.TryClaimBytes(
                        lease.ChunkIndex,
                        read,
                        out var acceptedBytes,
                        out var writeOffset,
                        out var reachedChunkEnd))
                {
                    break;
                }

                await context.BandwidthLimiter.ThrottleAsync(context.Item.Id, acceptedBytes, ct).ConfigureAwait(false);
                await bufferedWriter.AppendAsync(writeOffset, readBuffer.AsMemory(0, acceptedBytes), ct)
                    .ConfigureAwait(false);

                context.ReportLiveBytes(acceptedBytes);

                if (reachedChunkEnd)
                {
                    break;
                }
            }

            readCts.CancelAfter(Timeout.InfiniteTimeSpan);
            await bufferedWriter.FlushAsync(ct).ConfigureAwait(false);

            if (context.Coordinator.TryGetCurrentRange(lease.ChunkIndex, out var committed, out var expectedEnd) &&
                expectedEnd >= 0 &&
                committed <= expectedEnd)
            {
                throw new IOException($"Premature EOF on chunk {lease.ChunkIndex}: committed {committed}, expected > {expectedEnd}.");
            }

            context.Coordinator.MarkCompleted(lease.ChunkIndex);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await BestEffortFlushAsync(bufferedWriter, workerId).ConfigureAwait(false);
            throw new TimeoutException($"Worker {workerId} chunk {lease.ChunkIndex} stalled after {context.ReadTimeoutSeconds}s without data.");
        }
        catch (OperationCanceledException)
        {
            // Flush already-verified buffered bytes before suspending so Pause/Resume loses zero downloaded data.
            await BestEffortFlushAsync(bufferedWriter, workerId).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            // Preserve all already-received bytes on unexpected socket drops before retrying the remainder.
            await BestEffortFlushAsync(bufferedWriter, workerId).ConfigureAwait(false);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(readBuffer);
        }
    }

    private async Task BestEffortFlushAsync(ZeroMergeFileWriter.ChunkBufferedWriter bufferedWriter, int workerId)
    {
        try
        {
            await bufferedWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception flushEx)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(flushEx, "Best-effort flush failed for worker {WorkerId}", workerId);
            }
        }
    }

    private async Task<HttpResponseMessage> SendWithHttp3FallbackAsync(
        HttpClient client,
        Func<HttpRequestMessage> requestFactory,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        var probeRequest = requestFactory();
        var isHttps = string.Equals(probeRequest.RequestUri?.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
        var hostKey = probeRequest.RequestUri?.Authority ?? string.Empty;

        if (isHttps && !_http3DisabledHosts.ContainsKey(hostKey))
        {
            probeRequest.Version = HttpVersion.Version30;
            probeRequest.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;

            try
            {
                return await client.SendAsync(probeRequest, completionOption, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsQuicOrHttp3Failure(ex, ct))
            {
                probeRequest.Dispose();
                _http3DisabledHosts.TryAdd(hostKey, 0);
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug(ex, "HTTP/3 unavailable for {Host}; silently falling back to HTTP/2 / HTTP/1.1.", hostKey);
                }
            }
        }
        else
        {
            probeRequest.Dispose();
        }

        var fallbackRequest = requestFactory();
        fallbackRequest.Version = HttpVersion.Version20;
        fallbackRequest.VersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        return await client.SendAsync(fallbackRequest, completionOption, ct).ConfigureAwait(false);
    }

    private static bool IsQuicOrHttp3Failure(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || ex is OperationCanceledException)
        {
            return false;
        }

        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is NotSupportedException or PlatformNotSupportedException)
            {
                return true;
            }

            var typeName = current.GetType().Name;
            if (typeName.Contains("Quic", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return ex is HttpRequestException hre &&
               (hre.Message.Contains("QUIC", StringComparison.OrdinalIgnoreCase) ||
                hre.Message.Contains("HTTP/3", StringComparison.OrdinalIgnoreCase) ||
                hre.Message.Contains("HTTP_3", StringComparison.OrdinalIgnoreCase));
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        AuthConfig? auth)
    {
        var request = new HttpRequestMessage(method, uri);

        if (headers is not null)
        {
            foreach (var (key, value) in headers)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    continue;
                }

                request.Headers.TryAddWithoutValidation(key, value);
            }
        }

        if (!string.IsNullOrWhiteSpace(cookies))
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        if (auth is not null)
        {
            switch (auth.Type)
            {
                case AuthType.Basic when !string.IsNullOrEmpty(auth.Username):
                    var raw = $"{auth.Username}:{auth.PasswordOrToken ?? string.Empty}";
                    var token = Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
                    request.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
                    break;

                case AuthType.Bearer when !string.IsNullOrWhiteSpace(auth.PasswordOrToken):
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.PasswordOrToken);
                    break;
            }
        }

        if (request.Headers.UserAgent.Count == 0)
        {
            request.Headers.TryAddWithoutValidation("User-Agent", "JustDownIt/0.1 (Windows NT)");
        }

        return request;
    }

    private static string ResolveFilename(HttpResponseMessage response, Uri uri, string? explicitFilename)
    {
        if (!string.IsNullOrWhiteSpace(explicitFilename))
        {
            return SanitizeFilename(explicitFilename);
        }

        var cd = response.Content.Headers.ContentDisposition;
        var candidate = cd?.FileNameStar ?? cd?.FileName;
        if (!string.IsNullOrWhiteSpace(candidate))
        {
            return SanitizeFilename(candidate.Trim('"'));
        }

        var pathSegment = Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath));
        return string.IsNullOrWhiteSpace(pathSegment)
            ? "download.bin"
            : SanitizeFilename(pathSegment);
    }

    private static string SanitizeFilename(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "download.bin" : cleaned;
    }

    private HttpClient GetClient(ProxyConfig? proxy, out HttpClient? disposableProxyClient)
    {
        if (proxy is null || proxy.Type == ProxyType.None)
        {
            disposableProxyClient = null;
            return _directClient;
        }

        disposableProxyClient = CreateHttpClient(proxy);
        return disposableProxyClient;
    }

    private static HttpClient CreateHttpClient(ProxyConfig? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = true,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes(1),
            EnableMultipleHttp2Connections = true,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests,
            KeepAlivePingDelay = TimeSpan.FromSeconds(15),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(5),
            MaxConnectionsPerServer = 64,
            UseCookies = false
        };

        var webProxy = proxy?.ToWebProxy();
        if (webProxy is not null)
        {
            handler.UseProxy = true;
            handler.Proxy = webProxy;
        }

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    public void Dispose()
    {
        _directClient.Dispose();
    }

    private sealed class NonRetryableHttpException : Exception
    {
        public NonRetryableHttpException(HttpStatusCode statusCode, string message) : base(message)
        {
            StatusCode = statusCode;
        }

        public HttpStatusCode StatusCode { get; }
    }

    private sealed class RetryableHttpException : Exception
    {
        public RetryableHttpException(HttpStatusCode statusCode, TimeSpan? retryAfter, string message) : base(message)
        {
            StatusCode = statusCode;
            RetryAfter = retryAfter;
        }

        public HttpStatusCode StatusCode { get; }
        public TimeSpan? RetryAfter { get; }
    }
}
