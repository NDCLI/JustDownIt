using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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

namespace JustDownIt.Tests.Milestone1;

internal sealed class TestHttpServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private int _remainingDisconnects;
    private int _remainingPrematureEofs;

    private TestHttpServer(WebApplication app, byte[] payload, string baseUrl)
    {
        _app = app;
        Payload = payload;
        BaseUrl = baseUrl;
        Sha256Hex = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
    }

    public byte[] Payload { get; }
    public string BaseUrl { get; }
    public string Sha256Hex { get; }
    public bool SupportsRanges { get; set; } = true;
    public long? SlowRangeStartOffset { get; set; }
    public int SlowSliceDelayMs { get; set; }
    public int GlobalSliceDelayMs { get; set; }
    public int DisconnectAfterBytes { get; set; }
    public int PrematureEofAfterBytes { get; set; }
    public bool ReturnForbiddenOnExpiredPath { get; set; }
    public ConcurrentBag<Dictionary<string, string>> CapturedHeaders { get; } = [];
    public ConcurrentBag<string> CapturedRanges { get; } = [];

    public int RemainingDisconnects
    {
        get => Volatile.Read(ref _remainingDisconnects);
        set => Volatile.Write(ref _remainingDisconnects, value);
    }

    public int RemainingPrematureEofs
    {
        get => Volatile.Read(ref _remainingPrematureEofs);
        set => Volatile.Write(ref _remainingPrematureEofs, value);
    }

    public static Task<TestHttpServer> StartAsync(int payloadSizeBytes)
    {
        var payload = new byte[payloadSizeBytes];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)((i * 31 + 17) & 0xFF);
        }

        return StartWithPayloadAsync(payload);
    }

    public static async Task<TestHttpServer> StartWithPayloadAsync(byte[] payload)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
        });

        var app = builder.Build();
        TestHttpServer? holder = null;

        app.MapMethods("/{**slug}", ["HEAD", "GET"], async context =>
        {
            if (holder is null)
            {
                context.Response.StatusCode = 503;
                return;
            }

            await holder.HandleRequestAsync(context).ConfigureAwait(false);
        });

        await app.StartAsync().ConfigureAwait(false);
        var url = app.Urls.First();
        holder = new TestHttpServer(app, payload, url);
        return holder;
    }

    private async Task HandleRequestAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";

        var headersSnapshot = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var h in context.Request.Headers)
        {
            headersSnapshot[h.Key] = h.Value.ToString();
        }

        CapturedHeaders.Add(headersSnapshot);

        if (ReturnForbiddenOnExpiredPath &&
            path.Contains("expired", StringComparison.OrdinalIgnoreCase) &&
            HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var filename = Path.GetFileName(path.Trim('/'));
        if (string.IsNullOrWhiteSpace(filename))
        {
            filename = "payload.bin";
        }

        context.Response.Headers["Content-Disposition"] = $"attachment; filename=\"{filename}\"";
        if (SupportsRanges)
        {
            context.Response.Headers["Accept-Ranges"] = "bytes";
        }

        var totalLength = Payload.LongLength;
        long start = 0;
        var end = totalLength - 1;
        var isPartial = false;

        if (SupportsRanges &&
            context.Request.Headers.TryGetValue("Range", out var rangeValues) &&
            TryParseRange(rangeValues.ToString(), totalLength, out var reqStart, out var reqEnd))
        {
            start = reqStart;
            end = reqEnd;
            isPartial = true;
            CapturedRanges.Add($"{start}-{end}");
            context.Response.StatusCode = StatusCodes.Status206PartialContent;
            context.Response.Headers["Content-Range"] = $"bytes {start}-{end}/{totalLength}";
        }
        else
        {
            context.Response.StatusCode = StatusCodes.Status200OK;
        }

        var contentLength = end - start + 1;
        context.Response.ContentType = "application/octet-stream";
        var simulateCleanEof = HttpMethods.IsGet(context.Request.Method) &&
                               PrematureEofAfterBytes > 0 &&
                               Volatile.Read(ref _remainingPrematureEofs) > 0;
        if (!simulateCleanEof)
        {
            context.Response.ContentLength = contentLength;
        }

        if (HttpMethods.IsHead(context.Request.Method))
        {
            return;
        }

        const int sliceSize = 32_768;
        var current = start;
        var sentForThisRequest = 0;
        var isSlowRange = SlowRangeStartOffset.HasValue && start == SlowRangeStartOffset.Value;

        while (current <= end && !context.RequestAborted.IsCancellationRequested)
        {
            var count = (int)Math.Min(sliceSize, end - current + 1);
            await context.Response.Body.WriteAsync(Payload.AsMemory((int)current, count), context.RequestAborted)
                .ConfigureAwait(false);
            await context.Response.Body.FlushAsync(context.RequestAborted).ConfigureAwait(false);

            current += count;
            sentForThisRequest += count;

            if (DisconnectAfterBytes > 0 &&
                sentForThisRequest >= DisconnectAfterBytes &&
                TryConsumeDisconnect())
            {
                context.Abort();
                return;
            }

            if (simulateCleanEof &&
                sentForThisRequest >= PrematureEofAfterBytes &&
                TryConsumePrematureEof())
            {
                return;
            }

            if (isSlowRange && SlowSliceDelayMs > 0)
            {
                await Task.Delay(SlowSliceDelayMs, context.RequestAborted).ConfigureAwait(false);
            }
            else if (GlobalSliceDelayMs > 0)
            {
                await Task.Delay(GlobalSliceDelayMs, context.RequestAborted).ConfigureAwait(false);
            }
        }

        _ = isPartial;
    }

    private bool TryConsumeDisconnect()
    {
        while (true)
        {
            var current = Volatile.Read(ref _remainingDisconnects);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _remainingDisconnects, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    private bool TryConsumePrematureEof()
    {
        while (true)
        {
            var current = Volatile.Read(ref _remainingPrematureEofs);
            if (current <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _remainingPrematureEofs, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    private static bool TryParseRange(string header, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;

        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var parts = header["bytes=".Length..].Split('-', 2);
        if (parts.Length != 2 || !long.TryParse(parts[0], out start))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(parts[1]) && long.TryParse(parts[1], out var parsedEnd))
        {
            end = Math.Min(parsedEnd, totalLength - 1);
        }

        return start >= 0 && start <= end;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
    }
}
