using JustDownIt.Core.Models;

namespace JustDownIt.Core.Automation;

public interface ISiteRulesService
{
    SiteRule? Match(Uri uri);
    IReadOnlyList<SiteRule> GetRules();
    DownloadRequest ApplyRule(DownloadRequest request);
}

/// <summary>
/// Resolves persistent per-domain download rules (max connections, speed cap, save directory,
/// proxy, custom headers, sequential mode, TLS impersonation) from <see cref="PortableSettings.SiteRules"/>.
/// </summary>
public sealed class SiteRulesService : ISiteRulesService
{
    private readonly PortableSettings _settings;

    public SiteRulesService(PortableSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    public IReadOnlyList<SiteRule> GetRules() => _settings.SiteRules;

    public SiteRule? Match(Uri uri)
    {
        if (uri is null || string.IsNullOrWhiteSpace(uri.Host) || _settings.SiteRules.Count == 0)
        {
            return null;
        }

        var host = uri.Host.Trim().ToLowerInvariant();
        SiteRule? bestMatch = null;
        var bestScore = -1;

        foreach (var rule in _settings.SiteRules)
        {
            if (rule is null || !rule.IsEnabled || string.IsNullOrWhiteSpace(rule.DomainPattern))
            {
                continue;
            }

            var pattern = rule.DomainPattern.Trim().ToLowerInvariant();
            var score = ComputeMatchScore(host, pattern);
            if (score > bestScore)
            {
                bestScore = score;
                bestMatch = rule;
            }
        }

        return bestMatch;
    }

    public DownloadRequest ApplyRule(DownloadRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (!Uri.TryCreate(request.Url, UriKind.Absolute, out var uri))
        {
            return request;
        }

        var rule = Match(uri);
        if (rule is null)
        {
            return request;
        }

        Dictionary<string, string>? mergedHeaders = null;
        if (rule.CustomHeaders is { Count: > 0 } || request.Headers is { Count: > 0 })
        {
            mergedHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (rule.CustomHeaders is not null)
            {
                foreach (var (k, v) in rule.CustomHeaders)
                {
                    if (!string.IsNullOrWhiteSpace(k))
                    {
                        mergedHeaders[k] = v;
                    }
                }
            }

            if (request.Headers is not null)
            {
                foreach (var (k, v) in request.Headers)
                {
                    if (!string.IsNullOrWhiteSpace(k))
                    {
                        mergedHeaders[k] = v;
                    }
                }
            }
        }

        var effectiveMaxConn = rule.MaxConnections is > 0
            ? Math.Clamp(rule.MaxConnections.Value, 1, 48)
            : request.MaxConnections;

        var effectiveSpeed = request.SpeedLimitBps > 0
            ? request.SpeedLimitBps
            : Math.Max(0, rule.SpeedLimitBps ?? 0);

        var effectiveSaveDir = !string.IsNullOrWhiteSpace(rule.SaveDirectory) &&
                               string.Equals(
                                   Path.GetFullPath(request.SaveDirectory),
                                   Path.GetFullPath(_settings.DefaultDownloadDirectory),
                                   StringComparison.OrdinalIgnoreCase)
            ? rule.SaveDirectory.Trim()
            : request.SaveDirectory;

        return new DownloadRequest
        {
            Url = request.Url,
            SaveDirectory = effectiveSaveDir,
            Filename = request.Filename,
            QueueId = request.QueueId,
            Category = request.Category,
            MaxConnections = effectiveMaxConn,
            SpeedLimitBps = effectiveSpeed,
            Headers = mergedHeaders,
            Cookies = request.Cookies,
            Auth = request.Auth,
            Proxy = request.Proxy ?? rule.Proxy,
            ExpectedHashAlgo = request.ExpectedHashAlgo,
            ExpectedHashValue = request.ExpectedHashValue,
            MirrorUrls = request.MirrorUrls,
            SequentialMode = request.SequentialMode || rule.SequentialMode,
            AutoStart = request.AutoStart
        };
    }

    internal static int ComputeMatchScore(string host, string pattern)
    {
        if (string.Equals(host, pattern, StringComparison.OrdinalIgnoreCase))
        {
            // Exact match always wins over wildcard.
            return 10_000 + pattern.Length;
        }

        var suffix = pattern.StartsWith("*.", StringComparison.Ordinal)
            ? pattern[1..]
            : (pattern.StartsWith('.') ? pattern : "." + pattern);

        if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return suffix.Length;
        }

        return -1;
    }
}
