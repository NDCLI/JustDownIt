using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Tests.CoreUpgrades;

/// <summary>
/// Synthetic chaos HTTP lab server capable of injecting silent remote file mutations
/// (without changing ETag/Last-Modified/size), transient 429s, bad Content-Range headers,
/// failing mirrors, and byte-level traffic accounting.
/// </summary>
internal sealed class ChaosHttpLabServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private byte[] _payload;
    private long _totalGetBytesServed;
    private int _remainingRateLimits;
    private int _remainingFailMirrorRequests;

    private ChaosHttpLabServer(WebApplication app, byte[] payload, string baseUrl)
    {
        _app = app;
        _payload = payload;
        BaseUrl = baseUrl;
    }

    public string BaseUrl { get; }
    public byte[] Payload => Volatile.Read(ref _payload);
    public string Sha256Hex => Convert.ToHexString(SHA256.HashData(Payload)).ToLowerInvariant();
    public long TotalGetBytesServed => Interlocked.Read(ref _totalGetBytesServed);
    public bool OmitETagAndLastModified { get; set; }
    public int SliceDelayMs { get; set; }
    public ConcurrentBag<Dictionary<string, string>> CapturedHeaders { get; } = [];
    public ConcurrentBag<string> CapturedRanges { get; } = [];
    public ConcurrentBag<string> CapturedPaths { get; } = [];
    public ConcurrentDictionary<string, byte[]> ExtraPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

    public int RemainingRateLimits
    {
        get => Volatile.Read(ref _remainingRateLimits);
        set => Volatile.Write(ref _remainingRateLimits, value);
    }

    public int RemainingFailMirrorRequests
    {
        get => Volatile.Read(ref _remainingFailMirrorRequests);
        set => Volatile.Write(ref _remainingFailMirrorRequests, value);
    }

    public void ReplacePayloadSilently(byte[] newPayload)
    {
        Volatile.Write(ref _payload, newPayload);
    }

    public void ResetByteCounter() => Interlocked.Exchange(ref _totalGetBytesServed, 0);

    public static async Task<ChaosHttpLabServer> StartAsync(byte[] payload)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));

        var app = builder.Build();
        ChaosHttpLabServer? server = null;

        app.MapMethods("/{**slug}", ["HEAD", "GET"], async ctx =>
        {
            if (server is null)
            {
                ctx.Response.StatusCode = 503;
                return;
            }

            await server.HandleAsync(ctx).ConfigureAwait(false);
        });

        await app.StartAsync().ConfigureAwait(false);
        var url = app.Urls.First();
        server = new ChaosHttpLabServer(app, payload, url);
        return server;
    }

    private async Task HandleAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "/";
        CapturedPaths.Add(path);

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in ctx.Request.Headers)
        {
            headers[kv.Key] = kv.Value.ToString();
        }

        CapturedHeaders.Add(headers);

        if (path.Contains("flaky-mirror", StringComparison.OrdinalIgnoreCase) &&
            HttpMethods.IsGet(ctx.Request.Method) &&
            Interlocked.Decrement(ref _remainingFailMirrorRequests) >= 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status502BadGateway;
            return;
        }

        if (HttpMethods.IsGet(ctx.Request.Method) && Interlocked.Decrement(ref _remainingRateLimits) >= 0)
        {
            ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            ctx.Response.Headers.RetryAfter = "1";
            return;
        }

        var data = ExtraPaths.TryGetValue(path, out var custom) ? custom : Payload;
        var total = data.Length;

        ctx.Response.Headers.AcceptRanges = "bytes";
        ctx.Response.ContentType = "application/octet-stream";
        if (!OmitETagAndLastModified)
        {
            ctx.Response.Headers.ETag = "\"chaos-fixed-etag\"";
        }

        if (HttpMethods.IsHead(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.ContentLength = total;
            return;
        }

        var rangeHeader = ctx.Request.Headers.Range.ToString();
        long start = 0;
        long end = total - 1;
        var isRange = false;

        if (!string.IsNullOrWhiteSpace(rangeHeader) && rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            CapturedRanges.Add(rangeHeader);
            var parts = rangeHeader[6..].Split('-');
            if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s))
            {
                start = s;
                if (!string.IsNullOrWhiteSpace(parts[1]) &&
                    long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var e))
                {
                    end = Math.Min(total - 1, e);
                }

                isRange = true;
            }
        }

        if (start < 0 || start >= total || end < start)
        {
            ctx.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
            return;
        }

        var len = (int)(end - start + 1);
        ctx.Response.StatusCode = isRange ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
        if (isRange)
        {
            ctx.Response.Headers.ContentRange = $"bytes {start}-{end}/{total}";
        }

        ctx.Response.ContentLength = len;

        var offset = (int)start;
        var remaining = len;
        while (remaining > 0)
        {
            var chunk = Math.Min(16_384, remaining);
            await ctx.Response.Body.WriteAsync(data.AsMemory(offset, chunk), ctx.RequestAborted).ConfigureAwait(false);
            Interlocked.Add(ref _totalGetBytesServed, chunk);
            offset += chunk;
            remaining -= chunk;
            if (SliceDelayMs > 0)
            {
                await Task.Delay(SliceDelayMs, ctx.RequestAborted).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
