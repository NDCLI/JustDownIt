using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Protocols;

public sealed record HostResolveResult(
    string ResolvedUrl,
    string? SuggestedFilename = null,
    IReadOnlyDictionary<string, string>? AdditionalHeaders = null,
    string? Cookies = null,
    string? ResolverName = null);

public interface IHostResolverService
{
    bool CanResolve(Uri uri);

    Task<HostResolveResult?> ResolveAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        CancellationToken ct = default);
}

/// <summary>
/// Resolves direct binary download URLs from intermediate landing pages on popular file hosts:
/// Google Drive (virus-scan confirmation bypass), MediaFire, Gofile, and Archive.org.
/// </summary>
public sealed partial class HostResolverService : IHostResolverService, IDisposable
{
    private const int MaxHtmlBytes = 2 * 1024 * 1024; // 2 MB cap
    private readonly HttpClient _directClient;
    private readonly ILogger<HostResolverService>? _logger;

    public HostResolverService(ILogger<HostResolverService>? logger = null, HttpMessageHandler? customHandler = null)
    {
        _logger = logger;
        _directClient = customHandler is not null
            ? new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) }
            : CreateClient(proxy: null);
    }

    public bool CanResolve(Uri uri)
    {
        if (uri is null || (!uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) &&
                            !uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var host = uri.Host;
        return IsGoogleDriveHost(host) ||
               IsMediaFireHost(host) ||
               IsGofileHost(host) ||
               IsArchiveOrgDetails(uri);
    }

    public async Task<HostResolveResult?> ResolveAsync(
        Uri uri,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        CancellationToken ct = default)
    {
        if (!CanResolve(uri))
        {
            return null;
        }

        HttpClient? proxyClient = null;
        var client = GetClient(proxy, out proxyClient);

        try
        {
            if (IsGoogleDriveHost(uri.Host))
            {
                return await ResolveGoogleDriveAsync(client, uri, headers, cookies, ct).ConfigureAwait(false);
            }

            if (IsMediaFireHost(uri.Host))
            {
                return await ResolveMediaFireAsync(client, uri, headers, cookies, ct).ConfigureAwait(false);
            }

            if (IsGofileHost(uri.Host))
            {
                return await ResolveGofileAsync(client, uri, headers, cookies, ct).ConfigureAwait(false);
            }

            if (IsArchiveOrgDetails(uri))
            {
                return await ResolveArchiveOrgAsync(client, uri, headers, cookies, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Host resolver failed for {Url}; falling back to direct URL.", uri.AbsoluteUri);
        }
        finally
        {
            proxyClient?.Dispose();
        }

        return null;
    }

    internal static string? TryExtractGoogleDriveFileId(Uri uri)
    {
        var pathMatch = GoogleDriveFileIdRegex().Match(uri.AbsolutePath);
        if (pathMatch.Success)
        {
            return pathMatch.Groups[1].Value;
        }

        var query = ParseQueryString(uri.Query);
        if (query.TryGetValue("id", out var id) && !string.IsNullOrWhiteSpace(id))
        {
            return id;
        }

        return null;
    }

    private static async Task<HostResolveResult?> ResolveGoogleDriveAsync(
        HttpClient client,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        CancellationToken ct)
    {
        var fileId = TryExtractGoogleDriveFileId(uri);
        if (string.IsNullOrWhiteSpace(fileId))
        {
            return null;
        }

        var directCandidate = new Uri(
            $"https://drive.usercontent.google.com/download?id={Uri.EscapeDataString(fileId)}&export=download&confirm=t",
            UriKind.Absolute);

        using var req = CreateRequest(HttpMethod.Get, directCandidate, headers, cookies);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        var mergedCookies = MergeSetCookies(cookies, resp);
        var contentType = resp.Content.Headers.ContentType?.MediaType ?? string.Empty;

        // If Google Drive already redirected to binary payload, return immediately!
        if (resp.IsSuccessStatusCode && !contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            var finalUrl = resp.RequestMessage?.RequestUri?.AbsoluteUri ?? directCandidate.AbsoluteUri;
            var filename = resp.Content.Headers.ContentDisposition?.FileNameStar?.Trim('"')
                           ?? resp.Content.Headers.ContentDisposition?.FileName?.Trim('"');
            return new HostResolveResult(finalUrl, filename, null, mergedCookies, "GoogleDrive");
        }

        if (!resp.IsSuccessStatusCode)
        {
            return new HostResolveResult(directCandidate.AbsoluteUri, null, null, mergedCookies, "GoogleDrive");
        }

        var html = await ReadBoundedTextAsync(resp.Content, ct).ConfigureAwait(false);
        var confirmedUrl = ParseGoogleDriveConfirmUrl(html, fileId);
        if (!string.IsNullOrWhiteSpace(confirmedUrl))
        {
            var filenameMatch = GoogleDriveFilenameRegex().Match(html);
            var suggested = filenameMatch.Success ? WebUtility.HtmlDecode(filenameMatch.Groups[1].Value.Trim()) : null;
            return new HostResolveResult(confirmedUrl, suggested, null, mergedCookies, "GoogleDrive");
        }

        return new HostResolveResult(directCandidate.AbsoluteUri, null, null, mergedCookies, "GoogleDrive");
    }

    internal static string? ParseGoogleDriveConfirmUrl(string html, string fileId)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var formMatch = GoogleDriveFormActionRegex().Match(html);
        var action = formMatch.Success
            ? WebUtility.HtmlDecode(formMatch.Groups[1].Value)
            : "https://drive.usercontent.google.com/download";

        var inputs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in HiddenInputRegex().Matches(html))
        {
            var name = WebUtility.HtmlDecode(m.Groups["name"].Value);
            var val = WebUtility.HtmlDecode(m.Groups["value"].Value);
            if (!string.IsNullOrWhiteSpace(name))
            {
                inputs[name] = val;
            }
        }

        if (inputs.Count > 0)
        {
            inputs.TryAdd("id", fileId);
            inputs.TryAdd("export", "download");
            inputs.TryAdd("confirm", "t");
            var qs = string.Join("&", inputs.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
            return action.Contains('?', StringComparison.Ordinal) ? $"{action}&{qs}" : $"{action}?{qs}";
        }

        var confirmMatch = GoogleDriveConfirmTokenRegex().Match(html);
        if (confirmMatch.Success)
        {
            var confirm = confirmMatch.Groups[1].Value;
            return $"https://drive.usercontent.google.com/download?id={Uri.EscapeDataString(fileId)}&export=download&confirm={Uri.EscapeDataString(confirm)}";
        }

        return null;
    }

    private static async Task<HostResolveResult?> ResolveMediaFireAsync(
        HttpClient client,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        CancellationToken ct)
    {
        if (!uri.AbsolutePath.Contains("/file/", StringComparison.OrdinalIgnoreCase) &&
            !uri.AbsolutePath.Contains("/download/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        using var req = CreateRequest(HttpMethod.Get, uri, headers, cookies);
        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var html = await ReadBoundedTextAsync(resp.Content, ct).ConfigureAwait(false);
        var direct = ParseMediaFireDirectUrl(html);
        if (string.IsNullOrWhiteSpace(direct))
        {
            return null;
        }

        var directUri = new Uri(direct, UriKind.Absolute);
        var suggested = Path.GetFileName(Uri.UnescapeDataString(directUri.AbsolutePath));
        return new HostResolveResult(
            directUri.AbsoluteUri,
            string.IsNullOrWhiteSpace(suggested) ? null : suggested,
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["Referer"] = uri.AbsoluteUri },
            MergeSetCookies(cookies, resp),
            "MediaFire");
    }

    internal static string? ParseMediaFireDirectUrl(string html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        var scrambled = MediaFireScrambledRegex().Match(html);
        if (scrambled.Success)
        {
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(scrambled.Groups[1].Value.Trim()));
                if (Uri.TryCreate(decoded, UriKind.Absolute, out _))
                {
                    return decoded;
                }
            }
            catch (FormatException)
            {
                // Fall back to direct href match.
            }
        }

        var hrefMatch = MediaFireDownloadButtonRegex().Match(html);
        if (hrefMatch.Success)
        {
            var candidate = WebUtility.HtmlDecode(hrefMatch.Groups[1].Value.Trim());
            if (Uri.TryCreate(candidate, UriKind.Absolute, out _))
            {
                return candidate;
            }
        }

        return null;
    }

    private static async Task<HostResolveResult?> ResolveGofileAsync(
        HttpClient client,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        CancellationToken ct)
    {
        var match = GofileContentIdRegex().Match(uri.AbsolutePath);
        if (!match.Success)
        {
            return null;
        }

        var contentId = match.Groups[1].Value;
        string? token = null;

        using (var accReq = CreateRequest(HttpMethod.Post, new Uri("https://api.gofile.io/accounts"), headers, cookies))
        using (var accResp = await client.SendAsync(accReq, ct).ConfigureAwait(false))
        {
            if (accResp.IsSuccessStatusCode)
            {
                var accJson = await ReadBoundedTextAsync(accResp.Content, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(accJson);
                if (doc.RootElement.TryGetProperty("data", out var data) &&
                    data.TryGetProperty("token", out var tokenEl))
                {
                    token = tokenEl.GetString();
                }
            }
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            return null;
        }

        var apiUri = new Uri($"https://api.gofile.io/contents/{Uri.EscapeDataString(contentId)}?wt=4fd6sg89d7s6");
        using var contentReq = CreateRequest(HttpMethod.Get, apiUri, headers, cookies);
        contentReq.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        using var contentResp = await client.SendAsync(contentReq, ct).ConfigureAwait(false);
        if (!contentResp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await ReadBoundedTextAsync(contentResp.Content, ct).ConfigureAwait(false);
        var parsed = ParseGofileContentJson(json, token);
        return parsed;
    }

    internal static HostResolveResult? ParseGofileContentJson(string json, string token)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) ||
            !data.TryGetProperty("children", out var children) ||
            children.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var child in children.EnumerateObject())
        {
            var obj = child.Value;
            if (obj.TryGetProperty("type", out var typeEl) &&
                string.Equals(typeEl.GetString(), "file", StringComparison.OrdinalIgnoreCase) &&
                obj.TryGetProperty("link", out var linkEl))
            {
                var link = linkEl.GetString();
                if (!string.IsNullOrWhiteSpace(link) && Uri.TryCreate(link, UriKind.Absolute, out _))
                {
                    var name = obj.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
                    return new HostResolveResult(
                        link,
                        name,
                        null,
                        $"accountToken={token}",
                        "Gofile");
                }
            }
        }

        return null;
    }

    private static async Task<HostResolveResult?> ResolveArchiveOrgAsync(
        HttpClient client,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        CancellationToken ct)
    {
        var match = ArchiveDetailsRegex().Match(uri.AbsolutePath);
        if (!match.Success)
        {
            return null;
        }

        var identifier = match.Groups[1].Value;
        var metaUri = new Uri($"https://archive.org/metadata/{Uri.EscapeDataString(identifier)}");
        using var req = CreateRequest(HttpMethod.Get, metaUri, headers, cookies);
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            return null;
        }

        var json = await ReadBoundedTextAsync(resp.Content, ct).ConfigureAwait(false);
        return ParseArchiveOrgMetadataJson(json, identifier);
    }

    internal static HostResolveResult? ParseArchiveOrgMetadataJson(string json, string identifier)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        string? bestName = null;
        long bestSize = -1;

        foreach (var file in files.EnumerateArray())
        {
            var source = file.TryGetProperty("source", out var srcEl) ? srcEl.GetString() : null;
            if (!string.Equals(source, "original", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var name = file.TryGetProperty("name", out var nameEl) ? nameEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) ||
                name.EndsWith("_meta.xml", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("_files.xml", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("_meta.sqlite", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            long size = 0;
            if (file.TryGetProperty("size", out var sizeEl))
            {
                if (sizeEl.ValueKind == JsonValueKind.Number && sizeEl.TryGetInt64(out var n))
                {
                    size = n;
                }
                else if (sizeEl.ValueKind == JsonValueKind.String && long.TryParse(sizeEl.GetString(), out var parsed))
                {
                    size = parsed;
                }
            }

            if (size > bestSize)
            {
                bestSize = size;
                bestName = name;
            }
        }

        if (string.IsNullOrWhiteSpace(bestName))
        {
            return null;
        }

        var escapedPath = string.Join("/", bestName.Split('/').Select(Uri.EscapeDataString));
        var url = $"https://archive.org/download/{Uri.EscapeDataString(identifier)}/{escapedPath}";
        return new HostResolveResult(url, Path.GetFileName(bestName), null, null, "ArchiveOrg");
    }

    private static bool IsGoogleDriveHost(string host) =>
        host.Equals("drive.google.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("docs.google.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("drive.usercontent.google.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsMediaFireHost(string host) =>
        host.Equals("mediafire.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".mediafire.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsGofileHost(string host) =>
        host.Equals("gofile.io", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".gofile.io", StringComparison.OrdinalIgnoreCase);

    private static bool IsArchiveOrgDetails(Uri uri) =>
        (uri.Host.Equals("archive.org", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".archive.org", StringComparison.OrdinalIgnoreCase)) &&
        uri.AbsolutePath.StartsWith("/details/", StringComparison.OrdinalIgnoreCase);

    private static Dictionary<string, string> ParseQueryString(string query)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(query))
        {
            return dict;
        }

        var trimmed = query.TrimStart('?');
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0)
            {
                dict[Uri.UnescapeDataString(pair[..idx])] = Uri.UnescapeDataString(pair[(idx + 1)..]);
            }
        }

        return dict;
    }

    private static string? MergeSetCookies(string? existingCookies, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var setCookies))
        {
            return existingCookies;
        }

        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(existingCookies))
        {
            parts.Add(existingCookies.Trim().TrimEnd(';'));
        }

        foreach (var header in setCookies)
        {
            var firstSemi = header.IndexOf(';');
            var kv = firstSemi > 0 ? header[..firstSemi].Trim() : header.Trim();
            if (!string.IsNullOrWhiteSpace(kv))
            {
                parts.Add(kv);
            }
        }

        return parts.Count > 0 ? string.Join("; ", parts) : existingCookies;
    }

    private static async Task<string> ReadBoundedTextAsync(HttpContent content, CancellationToken ct)
    {
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        var buf = new byte[16_384];
        var total = 0;
        while (total < MaxHtmlBytes)
        {
            var toRead = Math.Min(buf.Length, MaxHtmlBytes - total);
            var n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                break;
            }

            ms.Write(buf, 0, n);
            total += n;
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static HttpRequestMessage CreateRequest(
        HttpMethod method,
        Uri uri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies)
    {
        var req = new HttpRequestMessage(method, uri);
        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    req.Headers.TryAddWithoutValidation(k, v);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(cookies))
        {
            req.Headers.TryAddWithoutValidation("Cookie", cookies);
        }

        if (req.Headers.UserAgent.Count == 0)
        {
            req.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        }

        return req;
    }

    private HttpClient GetClient(ProxyConfig? proxy, out HttpClient? disposableProxyClient)
    {
        var webProxy = proxy?.ToWebProxy();
        if (webProxy is null)
        {
            disposableProxyClient = null;
            return _directClient;
        }

        disposableProxyClient = CreateClient(webProxy);
        return disposableProxyClient;
    }

    private static HttpClient CreateClient(IWebProxy? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            UseCookies = false,
            Proxy = proxy,
            UseProxy = proxy is not null,
            ConnectTimeout = TimeSpan.FromSeconds(15)
        };

        return new HttpClient(handler, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    public void Dispose() => _directClient.Dispose();

    [GeneratedRegex(@"/file/d/([A-Za-z0-9_-]{10,})", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleDriveFileIdRegex();

    [GeneratedRegex(@"<form[^>]+id=[""']download-form[""'][^>]+action=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleDriveFormActionRegex();

    [GeneratedRegex(@"<input[^>]+type=[""']hidden[""'][^>]+name=[""'](?<name>[^""']+)[""'][^>]+value=[""'](?<value>[^""']*)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex HiddenInputRegex();

    [GeneratedRegex(@"confirm=([0-9A-Za-z_-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleDriveConfirmTokenRegex();

    [GeneratedRegex(@"class=[""']uc-name-size[""'][^>]*><a[^>]*>([^<]+)</a>", RegexOptions.IgnoreCase)]
    private static partial Regex GoogleDriveFilenameRegex();

    [GeneratedRegex(@"data-scrambled-url=[""']([^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex MediaFireScrambledRegex();

    [GeneratedRegex(@"id=[""']downloadButton[""'][^>]+href=[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase)]
    private static partial Regex MediaFireDownloadButtonRegex();

    [GeneratedRegex(@"/d/([A-Za-z0-9]+)", RegexOptions.IgnoreCase)]
    private static partial Regex GofileContentIdRegex();

    [GeneratedRegex(@"^/details/([^/?#]+)", RegexOptions.IgnoreCase)]
    private static partial Regex ArchiveDetailsRegex();
}
