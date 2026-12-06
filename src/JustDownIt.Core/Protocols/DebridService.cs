using System.Net.Http.Headers;
using System.Text.Json;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Protocols;

public sealed record DebridUnrestrictResult(
    string DirectUrl,
    string? Filename,
    long? FileSizeBytes,
    string ProviderName);

public sealed record DebridAccountInfo(
    bool IsValid,
    string ProviderName,
    string? Username,
    string? AccountType,
    string Message);

public interface IDebridService
{
    bool IsConfigured { get; }
    string ActiveProviderName { get; }

    Task<DebridUnrestrictResult?> UnrestrictLinkAsync(string url, CancellationToken ct = default);
    Task<DebridAccountInfo> VerifyAccountAsync(string provider, string apiKey, CancellationToken ct = default);
}

/// <summary>
/// Multi-provider Debrid integration supporting Real-Debrid, AllDebrid, Premiumize, and TorBox.
/// Unrestricts hoster links into high-speed direct CDN links when enabled by the user.
/// API keys are stored encrypted via Windows DPAPI (<c>SecretProtector</c>).
/// </summary>
public sealed class DebridService : IDebridService, IDisposable
{
    public static readonly IReadOnlyList<string> SupportedProviders =
        ["RealDebrid", "AllDebrid", "Premiumize", "TorBox"];

    private readonly PortableSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly ILogger<DebridService>? _logger;

    public DebridService(
        PortableSettings settings,
        ILogger<DebridService>? logger = null,
        HttpMessageHandler? customHandler = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger;
        _ownsClient = customHandler is null;
        _httpClient = customHandler is not null
            ? new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(25) }
            : new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
    }

    public bool IsConfigured =>
        _settings.EnableDebrid && !string.IsNullOrWhiteSpace(_settings.DebridApiKey);

    public string ActiveProviderName =>
        string.IsNullOrWhiteSpace(_settings.DebridProvider) ? "RealDebrid" : _settings.DebridProvider.Trim();

    public async Task<DebridUnrestrictResult?> UnrestrictLinkAsync(string url, CancellationToken ct = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.IsLoopback)
        {
            return null;
        }

        var provider = ActiveProviderName;
        var apiKey = _settings.DebridApiKey.Trim();

        try
        {
            return provider.ToUpperInvariant() switch
            {
                "REALDEBRID" or "REAL-DEBRID" => await UnrestrictRealDebridAsync(uri.AbsoluteUri, apiKey, ct).ConfigureAwait(false),
                "ALLDEBRID" or "ALL-DEBRID" => await UnrestrictAllDebridAsync(uri.AbsoluteUri, apiKey, ct).ConfigureAwait(false),
                "PREMIUMIZE" => await UnrestrictPremiumizeAsync(uri.AbsoluteUri, apiKey, ct).ConfigureAwait(false),
                "TORBOX" => await UnrestrictTorBoxAsync(uri.AbsoluteUri, apiKey, ct).ConfigureAwait(false),
                _ => null
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Debrid ({Provider}) unrestrict failed for {Url}; continuing with direct link.", provider, url);
            return null;
        }
    }

    public async Task<DebridAccountInfo> VerifyAccountAsync(string provider, string apiKey, CancellationToken ct = default)
    {
        var normalizedProvider = string.IsNullOrWhiteSpace(provider) ? "RealDebrid" : provider.Trim();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new DebridAccountInfo(false, normalizedProvider, null, null, "API key is empty.");
        }

        try
        {
            switch (normalizedProvider.ToUpperInvariant())
            {
                case "REALDEBRID":
                case "REAL-DEBRID":
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.real-debrid.com/rest/1.0/user");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                    using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                    var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new DebridAccountInfo(false, "RealDebrid", null, null, $"HTTP {(int)resp.StatusCode}");
                    }

                    using var doc = JsonDocument.Parse(json);
                    var user = doc.RootElement.TryGetProperty("username", out var u) ? u.GetString() : null;
                    var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;
                    return new DebridAccountInfo(true, "RealDebrid", user, type, $"Connected as {user ?? "user"} ({type ?? "ok"}).");
                }

                case "ALLDEBRID":
                case "ALL-DEBRID":
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.alldebrid.com/v4/user?agent=JustDownIt");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                    using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                    var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new DebridAccountInfo(false, "AllDebrid", null, null, $"HTTP {(int)resp.StatusCode}");
                    }

                    using var doc = JsonDocument.Parse(json);
                    var ok = doc.RootElement.TryGetProperty("status", out var s) &&
                             string.Equals(s.GetString(), "success", StringComparison.OrdinalIgnoreCase);
                    if (!ok)
                    {
                        return new DebridAccountInfo(false, "AllDebrid", null, null, "Authentication rejected.");
                    }

                    var user = doc.RootElement.GetProperty("data").GetProperty("user").GetProperty("username").GetString();
                    return new DebridAccountInfo(true, "AllDebrid", user, "premium", $"Connected as {user ?? "user"}.");
                }

                case "PREMIUMIZE":
                {
                    var uri = $"https://www.premiumize.me/api/account/info?apikey={Uri.EscapeDataString(apiKey.Trim())}";
                    using var resp = await _httpClient.GetAsync(uri, ct).ConfigureAwait(false);
                    var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new DebridAccountInfo(false, "Premiumize", null, null, $"HTTP {(int)resp.StatusCode}");
                    }

                    using var doc = JsonDocument.Parse(json);
                    var ok = doc.RootElement.TryGetProperty("status", out var s) &&
                             string.Equals(s.GetString(), "success", StringComparison.OrdinalIgnoreCase);
                    var custId = doc.RootElement.TryGetProperty("customer_id", out var c) ? c.ToString() : null;
                    return ok
                        ? new DebridAccountInfo(true, "Premiumize", custId, "premium", $"Connected (ID {custId ?? "ok"}).")
                        : new DebridAccountInfo(false, "Premiumize", null, null, "Invalid Premiumize API key.");
                }

                case "TORBOX":
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, "https://api.torbox.app/v1/api/user/me");
                    req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey.Trim());
                    using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
                    var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        return new DebridAccountInfo(false, "TorBox", null, null, $"HTTP {(int)resp.StatusCode}");
                    }

                    using var doc = JsonDocument.Parse(json);
                    var ok = doc.RootElement.TryGetProperty("success", out var s) && s.GetBoolean();
                    var email = doc.RootElement.TryGetProperty("data", out var d) && d.TryGetProperty("email", out var e)
                        ? e.GetString()
                        : null;
                    return ok
                        ? new DebridAccountInfo(true, "TorBox", email, "active", $"Connected as {email ?? "user"}.")
                        : new DebridAccountInfo(false, "TorBox", null, null, "Invalid TorBox API key.");
                }

                default:
                    return new DebridAccountInfo(false, normalizedProvider, null, null, $"Unsupported provider '{normalizedProvider}'.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new DebridAccountInfo(false, normalizedProvider, null, null, ex.Message);
        }
    }

    private async Task<DebridUnrestrictResult?> UnrestrictRealDebridAsync(string url, string apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.real-debrid.com/rest/1.0/unrestrict/link")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("link", url)])
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseRealDebridUnrestrict(json);
    }

    private async Task<DebridUnrestrictResult?> UnrestrictAllDebridAsync(string url, string apiKey, CancellationToken ct)
    {
        var endpoint = $"https://api.alldebrid.com/v4/link/unlock?agent=JustDownIt&link={Uri.EscapeDataString(url)}";
        using var req = new HttpRequestMessage(HttpMethod.Get, endpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseAllDebridUnlock(json);
    }

    private async Task<DebridUnrestrictResult?> UnrestrictPremiumizeAsync(string url, string apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://www.premiumize.me/api/transfer/directdl")
        {
            Content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("apikey", apiKey),
                new KeyValuePair<string, string>("src", url)
            ])
        };
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParsePremiumizeDirectDl(json);
    }

    private async Task<DebridUnrestrictResult?> UnrestrictTorBoxAsync(string url, string apiKey, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.torbox.app/v1/api/webdl/createwebdownload")
        {
            Content = new FormUrlEncodedContent([new KeyValuePair<string, string>("link", url)])
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        using var resp = await _httpClient.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return ParseTorBoxWebDl(json);
    }

    internal static DebridUnrestrictResult? ParseRealDebridUnrestrict(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("download", out var dlEl))
        {
            return null;
        }

        var dl = dlEl.GetString();
        if (string.IsNullOrWhiteSpace(dl) || !Uri.TryCreate(dl, UriKind.Absolute, out _))
        {
            return null;
        }

        var filename = root.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
        long? size = root.TryGetProperty("filesize", out var fs) && fs.TryGetInt64(out var parsedSize) ? parsedSize : null;
        return new DebridUnrestrictResult(dl, filename, size, "RealDebrid");
    }

    internal static DebridUnrestrictResult? ParseAllDebridUnlock(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("status", out var statusEl) ||
            !string.Equals(statusEl.GetString(), "success", StringComparison.OrdinalIgnoreCase) ||
            !root.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("link", out var linkEl))
        {
            return null;
        }

        var link = linkEl.GetString();
        if (string.IsNullOrWhiteSpace(link) || !Uri.TryCreate(link, UriKind.Absolute, out _))
        {
            return null;
        }

        var filename = data.TryGetProperty("filename", out var fn) ? fn.GetString() : null;
        long? size = data.TryGetProperty("filesize", out var fs) && fs.TryGetInt64(out var parsedSize) ? parsedSize : null;
        return new DebridUnrestrictResult(link, filename, size, "AllDebrid");
    }

    internal static DebridUnrestrictResult? ParsePremiumizeDirectDl(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("status", out var statusEl) ||
            !string.Equals(statusEl.GetString(), "success", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (root.TryGetProperty("location", out var locEl))
        {
            var loc = locEl.GetString();
            if (!string.IsNullOrWhiteSpace(loc) && Uri.TryCreate(loc, UriKind.Absolute, out _))
            {
                var fn = root.TryGetProperty("filename", out var f) ? f.GetString() : null;
                long? sz = root.TryGetProperty("filesize", out var s) && s.TryGetInt64(out var ps) ? ps : null;
                return new DebridUnrestrictResult(loc, fn, sz, "Premiumize");
            }
        }

        if (root.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                if (item.TryGetProperty("link", out var linkEl))
                {
                    var link = linkEl.GetString();
                    if (!string.IsNullOrWhiteSpace(link) && Uri.TryCreate(link, UriKind.Absolute, out _))
                    {
                        var fn = item.TryGetProperty("path", out var p) ? Path.GetFileName(p.GetString()) : null;
                        long? sz = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var ps) ? ps : null;
                        return new DebridUnrestrictResult(link, fn, sz, "Premiumize");
                    }
                }
            }
        }

        return null;
    }

    internal static DebridUnrestrictResult? ParseTorBoxWebDl(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (!root.TryGetProperty("success", out var ok) || !ok.GetBoolean() ||
            !root.TryGetProperty("data", out var data))
        {
            return null;
        }

        var direct = data.TryGetProperty("download_url", out var u1) ? u1.GetString()
            : (data.TryGetProperty("url", out var u2) ? u2.GetString() : null);
        if (string.IsNullOrWhiteSpace(direct) || !Uri.TryCreate(direct, UriKind.Absolute, out _))
        {
            return null;
        }

        var fn = data.TryGetProperty("name", out var n) ? n.GetString() : null;
        long? sz = data.TryGetProperty("size", out var s) && s.TryGetInt64(out var ps) ? ps : null;
        return new DebridUnrestrictResult(direct, fn, sz, "TorBox");
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}
