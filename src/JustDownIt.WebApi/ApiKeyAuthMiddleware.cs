using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace JustDownIt.WebApi;

internal sealed class ApiKeyAuthMiddleware
{
    private const int MaxFailuresPerMinute = 20;
    private static readonly TimeSpan WindowDuration = TimeSpan.FromMinutes(1);

    private readonly RequestDelegate _next;
    private readonly byte[] _expectedKeyBytes;
    private readonly ConcurrentDictionary<string, FailureWindow> _failedAttempts = new(StringComparer.Ordinal);

    public ApiKeyAuthMiddleware(RequestDelegate next, string apiKey)
    {
        _next = next ?? throw new ArgumentNullException(nameof(next));
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        _expectedKeyBytes = Encoding.UTF8.GetBytes(apiKey);
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var path = context.Request.Path.Value ?? "/";
        if (string.Equals(path, "/", StringComparison.Ordinal))
        {
            await _next(context).ConfigureAwait(false);
            return;
        }

        var clientKey = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (IsRateLimited(clientKey))
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await context.Response.WriteAsJsonAsync(new { error = "Too many failed authentication attempts. Try again later." }).ConfigureAwait(false);
            return;
        }

        string? provided = null;
        if (context.Request.Headers.TryGetValue("X-Api-Key", out var headerValues))
        {
            provided = headerValues.ToString();
        }
        else if (path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase) &&
                 context.Request.Query.TryGetValue("access_token", out var queryValues))
        {
            // Browser WebSockets cannot send custom X-Api-Key headers during SignalR handshake;
            // restrict query-string tokens strictly to /hubs/* to avoid leaking keys in REST URLs/logs.
            provided = queryValues.ToString();
        }

        if (string.IsNullOrEmpty(provided))
        {
            // Aria2 JSON-RPC clients authenticate via params[0] = "token:<secret>" inside the JSON body;
            // let /jsonrpc reach Aria2JsonRpcHandler where fixed-time token validation runs.
            if (string.Equals(path, "/jsonrpc", StringComparison.OrdinalIgnoreCase))
            {
                await _next(context).ConfigureAwait(false);
                return;
            }

            RecordFailure(clientKey);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Missing API key." }).ConfigureAwait(false);
            return;
        }

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        if (providedBytes.Length != _expectedKeyBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(providedBytes, _expectedKeyBytes))
        {
            RecordFailure(clientKey);
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid API key." }).ConfigureAwait(false);
            return;
        }

        _failedAttempts.TryRemove(clientKey, out _);
        context.Items["JustDownIt.ApiKeyAuthenticated"] = true;
        await _next(context).ConfigureAwait(false);
    }

    private bool IsRateLimited(string clientKey)
    {
        if (!_failedAttempts.TryGetValue(clientKey, out var window))
        {
            return false;
        }

        var now = DateTimeOffset.UtcNow;
        if (now - window.WindowStartUtc >= WindowDuration)
        {
            _failedAttempts.TryRemove(clientKey, out _);
            return false;
        }

        return window.Count >= MaxFailuresPerMinute;
    }

    private void RecordFailure(string clientKey)
    {
        if (_failedAttempts.Count > 256)
        {
            _failedAttempts.Clear();
        }

        var now = DateTimeOffset.UtcNow;
        _failedAttempts.AddOrUpdate(
            clientKey,
            _ => new FailureWindow(now, 1),
            (_, existing) => now - existing.WindowStartUtc >= WindowDuration
                ? new FailureWindow(now, 1)
                : existing with { Count = existing.Count + 1 });
    }

    private sealed record FailureWindow(DateTimeOffset WindowStartUtc, int Count);
}
