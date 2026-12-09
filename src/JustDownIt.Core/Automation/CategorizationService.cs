using System.Text.RegularExpressions;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Automation;

/// <summary>
/// Resolves category & destination directory using strict precedence:
/// RegexFilename > RegexDomain > Custom Extension > Built-in Extension > General.
/// </summary>
public sealed class CategorizationService : ICategorizationService
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly (string Category, HashSet<string> Extensions)[] BuiltInGroups =
    [
        ("Video", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".avi", ".mov", ".webm", ".flv", ".ts", ".m4v" }),
        ("Audio", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".mp3", ".flac", ".wav", ".aac", ".m4a", ".ogg", ".opus" }),
        ("Archives", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".bz2", ".iso" }),
        ("Documents", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv" }),
        ("Programs", new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ".exe", ".msi", ".msix", ".appx", ".bat", ".ps1" })
    ];

    private readonly ICategoryRuleRepository _ruleRepository;
    private readonly PortableSettings? _settings;

    public CategorizationService(ICategoryRuleRepository ruleRepository, PortableSettings? settings = null)
    {
        _ruleRepository = ruleRepository ?? throw new ArgumentNullException(nameof(ruleRepository));
        _settings = settings;
    }

    public async Task<CategorizationResult> ResolveAsync(
        string filename,
        Uri sourceUri,
        string defaultRootDir,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filename);
        ArgumentNullException.ThrowIfNull(sourceUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(defaultRootDir);

        var rules = (await _ruleRepository.GetAllAsync(ct).ConfigureAwait(false))
            .Where(static r => r.IsEnabled)
            .OrderBy(static r => r.Priority)
            .ToList();

        // 1. RegexFilename (highest priority)
        foreach (var rule in rules.Where(static r => r.RuleType == CategoryRuleType.RegexFilename))
        {
            if (IsRegexMatch(filename, rule.Pattern))
            {
                return BuildResult(rule, defaultRootDir);
            }
        }

        // 2. RegexDomain
        var domainTarget = sourceUri.Host;
        var fullUrl = sourceUri.AbsoluteUri;
        foreach (var rule in rules.Where(static r => r.RuleType == CategoryRuleType.RegexDomain))
        {
            if (IsRegexMatch(domainTarget, rule.Pattern) || IsRegexMatch(fullUrl, rule.Pattern))
            {
                return BuildResult(rule, defaultRootDir);
            }
        }

        // 3. Custom Extension rules
        var ext = Path.GetExtension(filename);
        if (!string.IsNullOrEmpty(ext))
        {
            foreach (var rule in rules.Where(static r => r.RuleType == CategoryRuleType.Extension))
            {
                if (MatchesExtensionList(ext, rule.Pattern))
                {
                    return BuildResult(rule, defaultRootDir);
                }
            }

            // 4. Built-in extension mapping
            foreach (var (category, extensions) in BuiltInGroups)
            {
                if (extensions.Contains(ext))
                {
                    return new CategorizationResult(
                        category,
                        ResolveCategoryDirectory(category, defaultRootDir),
                        null);
                }
            }
        }

        return new CategorizationResult(
            "General",
            ResolveCategoryDirectory("General", defaultRootDir),
            null);
    }

    private string ResolveCategoryDirectory(string category, string defaultRootDir)
    {
        if (_settings is { EnablePerTypeDefaultFolders: true })
        {
            var configured = category switch
            {
                "Video" => _settings.DefaultVideoFolder,
                "Audio" => _settings.DefaultAudioFolder,
                "Documents" => _settings.DefaultDocumentsFolder,
                "Archives" => _settings.DefaultArchivesFolder,
                "Programs" => _settings.DefaultProgramsFolder,
                _ => _settings.DefaultOtherFolder
            };

            if (!string.IsNullOrWhiteSpace(configured))
            {
                return Path.GetFullPath(configured.Trim());
            }
        }

        return Path.Combine(Path.GetFullPath(defaultRootDir), category);
    }

    private static CategorizationResult BuildResult(CategoryRule rule, string defaultRootDir)
    {
        var dir = string.IsNullOrWhiteSpace(rule.TargetDirectory)
            ? Path.Combine(Path.GetFullPath(defaultRootDir), rule.CategoryName)
            : Path.GetFullPath(rule.TargetDirectory);
        return new CategorizationResult(rule.CategoryName, dir, rule.Id);
    }

    private static bool IsRegexMatch(string input, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var trimmed = pattern.Trim();

        // Support comma/semicolon-separated domain or wildcard patterns like "*.github.com, *.gitlab.com"
        // when the user enters glob syntax instead of raw regex.
        if (LooksLikeWildcardGlob(trimmed))
        {
            var globs = trimmed.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var glob in globs)
            {
                var converted = "^" + Regex.Escape(glob).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal) + "$";
                try
                {
                    if (Regex.IsMatch(input, converted, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout))
                    {
                        return true;
                    }
                }
                catch (RegexMatchTimeoutException)
                {
                    // Skip timed-out pattern.
                }
            }

            return false;
        }

        try
        {
            return Regex.IsMatch(input, trimmed, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (ArgumentException)
        {
            // Graceful fallback: treat malformed regex (e.g. "*.example.com") as wildcard glob.
            var converted = Regex.Escape(trimmed).Replace("\\*", ".*", StringComparison.Ordinal).Replace("\\?", ".", StringComparison.Ordinal);
            try
            {
                return Regex.IsMatch(input, converted, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
            }
            catch (RegexMatchTimeoutException)
            {
                return false;
            }
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool LooksLikeWildcardGlob(string pattern)
    {
        if (!pattern.Contains('*', StringComparison.Ordinal))
        {
            return false;
        }

        // If it starts with "*." or contains "*" without preceding regex quantifiers like ".*", "+", "^", "$", "(", "[", "\\"
        if (pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            return true;
        }

        return !pattern.Contains(".*", StringComparison.Ordinal) &&
               !pattern.Contains('^', StringComparison.Ordinal) &&
               !pattern.Contains('$', StringComparison.Ordinal) &&
               !pattern.Contains('\\', StringComparison.Ordinal) &&
               !pattern.Contains('[', StringComparison.Ordinal) &&
               !pattern.Contains('(', StringComparison.Ordinal);
    }

    private static bool MatchesExtensionList(string fileExtension, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        var tokens = pattern.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            var cleaned = token.TrimStart('*').Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                continue;
            }

            var normalized = cleaned.StartsWith('.') ? cleaned : "." + cleaned;
            if (string.Equals(fileExtension, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
