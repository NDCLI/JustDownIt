using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace JustDownIt.WebApi;

internal sealed class ApiKeyAuthMiddleware
{
    private readonly RequestDelegate _next;
    private readonly byte[] _expectedKeyBytes;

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
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Missing API key." }).ConfigureAwait(false);
            return;
        }

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        if (providedBytes.Length != _expectedKeyBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(providedBytes, _expectedKeyBytes))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new { error = "Invalid API key." }).ConfigureAwait(false);
            return;
        }

        await _next(context).ConfigureAwait(false);
    }
}
