using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Protocols;

/// <summary>
/// Manages verified multi-source mirror URLs for a single download.
/// Before allowing any mirror to participate, verifies exact content size and
/// head/middle/tail byte samples (<c>same_bytes</c>) against the primary URL,
/// strictly strips credentials (<c>Cookie</c>, <c>Authorization</c>, <c>Referer</c>)
/// on cross-origin mirrors, and automatically drops failing mirrors without aborting the task.
/// </summary>
public sealed class MirrorPool
{
    private const int SampleSliceBytes = 512;
    private const int MaxFailuresBeforeDrop = 2;

    private readonly Uri _primaryUri;
    private readonly List<Uri> _verifiedMirrors;
    private readonly ConcurrentDictionary<string, int> _failureCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _droppedMirrors = new(StringComparer.OrdinalIgnoreCase);

    public MirrorPool(Uri primaryUri, IEnumerable<Uri> verifiedMirrors)
    {
        _primaryUri = primaryUri ?? throw new ArgumentNullException(nameof(primaryUri));
        _verifiedMirrors = verifiedMirrors
            .Where(u => u is not null && !string.Equals(u.AbsoluteUri, primaryUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
            .DistinctBy(static u => u.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public Uri PrimaryUri => _primaryUri;
    public int VerifiedMirrorCount => _verifiedMirrors.Count;

    public IReadOnlyList<Uri> GetHealthySources()
    {
        var list = new List<Uri>(_verifiedMirrors.Count + 1) { _primaryUri };
        foreach (var mirror in _verifiedMirrors)
        {
            if (!_droppedMirrors.ContainsKey(mirror.AbsoluteUri))
            {
                list.Add(mirror);
            }
        }

        return list;
    }

    public Uri PickSource(int workerId, int attempt)
    {
        var healthy = GetHealthySources();
        if (healthy.Count == 1)
        {
            return _primaryUri;
        }

        // On retry attempts, shift index so a failed mirror immediately rotates to another source/primary.
        var idx = Math.Abs(workerId + attempt) % healthy.Count;
        return healthy[idx];
    }

    public bool IsPrimary(Uri uri) =>
        uri is not null && string.Equals(uri.AbsoluteUri, _primaryUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase);

    public bool ReportFailure(Uri targetUri)
    {
        if (targetUri is null || IsPrimary(targetUri))
        {
            return false;
        }

        var count = _failureCounts.AddOrUpdate(targetUri.AbsoluteUri, 1, static (_, prev) => prev + 1);
        if (count >= MaxFailuresBeforeDrop)
        {
            _droppedMirrors.TryAdd(targetUri.AbsoluteUri, 0);
            return true;
        }

        return false;
    }

    public static bool IsSameOrigin(Uri a, Uri b) =>
        string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase) &&
        a.Port == b.Port;

    /// <summary>
    /// Strips sensitive credentials (Cookie, Authorization, Referer) when targeting a cross-origin mirror.
    /// </summary>
    public static (IReadOnlyDictionary<string, string>? Headers, string? Cookies, AuthConfig? Auth) FilterCredentialsForTarget(
        Uri primaryUri,
        Uri targetUri,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        AuthConfig? auth)
    {
        if (IsSameOrigin(primaryUri, targetUri))
        {
            return (headers, cookies, auth);
        }

        Dictionary<string, string>? safeHeaders = null;
        if (headers is { Count: > 0 })
        {
            safeHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in headers)
            {
                if (string.Equals(k, "Cookie", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(k, "Authorization", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(k, "Referer", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                safeHeaders[k] = v;
            }
        }

        return (safeHeaders, null, null);
    }

    public static async Task<MirrorPool> VerifyAndBuildAsync(
        HttpClient client,
        Uri primaryUri,
        long expectedTotalBytes,
        IReadOnlyList<string> candidateUrls,
        IReadOnlyDictionary<string, string>? primaryHeaders,
        string? primaryCookies,
        AuthConfig? primaryAuth,
        Func<string, string, Task>? logCallback = null,
        CancellationToken ct = default)
    {
        if (candidateUrls.Count == 0 || expectedTotalBytes <= 0)
        {
            return new MirrorPool(primaryUri, []);
        }

        var parsedCandidates = candidateUrls
            .Where(static u => !string.IsNullOrWhiteSpace(u))
            .Select(static u => Uri.TryCreate(u.Trim(), UriKind.Absolute, out var parsed) ? parsed : null)
            .Where(u => u is not null &&
                        (u.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                         u.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)) &&
                        !string.Equals(u.AbsoluteUri, primaryUri.AbsoluteUri, StringComparison.OrdinalIgnoreCase))
            .Cast<Uri>()
            .DistinctBy(static u => u.AbsoluteUri, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (parsedCandidates.Count == 0)
        {
            return new MirrorPool(primaryUri, []);
        }

        var sampleOffsets = BuildSampleRanges(expectedTotalBytes);
        var primarySamples = new List<byte[]>(sampleOffsets.Count);

        using var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        verifyCts.CancelAfter(TimeSpan.FromSeconds(12));

        try
        {
            foreach (var (from, to) in sampleOffsets)
            {
                var sample = await FetchSampleRangeAsync(
                    client,
                    primaryUri,
                    from,
                    to,
                    expectedTotalBytes,
                    primaryHeaders,
                    primaryCookies,
                    primaryAuth,
                    verifyCts.Token).ConfigureAwait(false);
                if (sample is null)
                {
                    return new MirrorPool(primaryUri, []);
                }

                primarySamples.Add(sample);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new MirrorPool(primaryUri, []);
        }

        var verified = new ConcurrentBag<Uri>();
        var tasks = parsedCandidates.Select(async mirrorUri =>
        {
            try
            {
                var (safeHeaders, safeCookies, safeAuth) = FilterCredentialsForTarget(
                    primaryUri,
                    mirrorUri,
                    primaryHeaders,
                    primaryCookies,
                    primaryAuth);

                for (var i = 0; i < sampleOffsets.Count; i++)
                {
                    var (from, to) = sampleOffsets[i];
                    var mirrorSample = await FetchSampleRangeAsync(
                        client,
                        mirrorUri,
                        from,
                        to,
                        expectedTotalBytes,
                        safeHeaders,
                        safeCookies,
                        safeAuth,
                        verifyCts.Token).ConfigureAwait(false);

                    if (mirrorSample is null || !mirrorSample.AsSpan().SequenceEqual(primarySamples[i]))
                    {
                        if (logCallback is not null)
                        {
                            await logCallback(
                                "Warning",
                                $"Rejected mirror {mirrorUri.Host}: failed same_bytes identity check at offset {from}.").ConfigureAwait(false);
                        }

                        return;
                    }
                }

                verified.Add(mirrorUri);
                if (logCallback is not null)
                {
                    await logCallback(
                        "Info",
                        $"Verified mirror {mirrorUri.Host} via same_bytes ({sampleOffsets.Count} slices).").ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (logCallback is not null)
                {
                    await logCallback("Warning", $"Skipping unreachable mirror {mirrorUri.Host}: {ex.Message}").ConfigureAwait(false);
                }
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return new MirrorPool(primaryUri, verified);
    }

    internal static IReadOnlyList<(long From, long To)> BuildSampleRanges(long totalBytes)
    {
        if (totalBytes <= 0)
        {
            return [];
        }

        var list = new List<(long From, long To)>(3);
        var headEnd = Math.Min(totalBytes - 1, SampleSliceBytes - 1);
        list.Add((0, headEnd));

        if (totalBytes >= 4096)
        {
            var midStart = (totalBytes / 2) - (SampleSliceBytes / 2);
            var midEnd = Math.Min(totalBytes - 1, midStart + SampleSliceBytes - 1);
            list.Add((midStart, midEnd));
        }

        if (totalBytes >= SampleSliceBytes * 2)
        {
            var tailStart = totalBytes - SampleSliceBytes;
            list.Add((tailStart, totalBytes - 1));
        }

        return list;
    }

    private static async Task<byte[]?> FetchSampleRangeAsync(
        HttpClient client,
        Uri uri,
        long from,
        long to,
        long expectedTotalBytes,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        AuthConfig? auth,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Range = new RangeHeaderValue(from, to);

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

        if (auth is not null)
        {
            if (auth.Type == AuthType.Basic && !string.IsNullOrEmpty(auth.Username))
            {
                var token = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{auth.Username}:{auth.PasswordOrToken ?? string.Empty}"));
                req.Headers.Authorization = new AuthenticationHeaderValue("Basic", token);
            }
            else if (auth.Type == AuthType.Bearer && !string.IsNullOrWhiteSpace(auth.PasswordOrToken))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth.PasswordOrToken);
            }
        }

        if (req.Headers.UserAgent.Count == 0)
        {
            req.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
        }

        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode != HttpStatusCode.PartialContent)
        {
            return null;
        }

        var cr = resp.Content.Headers.ContentRange;
        if (cr?.Length is long len && len != expectedTotalBytes)
        {
            return null;
        }

        var expectedLen = (int)(to - from + 1);
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return bytes.Length == expectedLen ? bytes : null;
    }
}
