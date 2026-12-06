using System.Diagnostics;
using System.Globalization;
using System.Text;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging;

namespace JustDownIt.Core.Protocols;

public sealed record TlsImpersonationResult(
    bool Succeeded,
    long BytesDownloaded,
    string DiagnosticMessage);

public interface ITlsImpersonationService
{
    bool IsAvailable { get; }
    string? ResolveExecutablePath();

    Task<TlsImpersonationResult> DownloadAsync(
        string url,
        string destinationTempPath,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        string? profileOverride = null,
        CancellationToken ct = default);
}

/// <summary>
/// Opt-in browser-like TLS/HTTP2 fingerprint fallback backed by an external <c>curl-impersonate</c>
/// (BoringSSL) sidecar binary. Activated only when enabled in settings (or per-site rule) and a host
/// rejects standard Windows SChannel sockets with HTTP 403/412 TLS fingerprint blocks.
/// Sensitive headers, cookies, and URLs are fed via stdin (<c>--config -</c>) so secrets never leak
/// into OS process command lines. Does NOT attempt to solve or bypass CAPTCHAs.
/// </summary>
public sealed class TlsImpersonationService : ITlsImpersonationService
{
    private static readonly string[] CandidateBinaryNames =
    [
        "curl-impersonate.exe",
        "curl-impersonate-chrome.exe",
        "curl_chrome131.exe",
        "curl_chrome116.exe",
        "curl_ff117.exe"
    ];

    private readonly PortableSettings _settings;
    private readonly ILogger<TlsImpersonationService>? _logger;

    public TlsImpersonationService(
        PortableSettings settings,
        ILogger<TlsImpersonationService>? logger = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger;
    }

    public bool IsAvailable => !string.IsNullOrWhiteSpace(ResolveExecutablePath());

    public string? ResolveExecutablePath()
    {
        if (!string.IsNullOrWhiteSpace(_settings.CurlImpersonatePath) &&
            File.Exists(_settings.CurlImpersonatePath.Trim()))
        {
            return Path.GetFullPath(_settings.CurlImpersonatePath.Trim());
        }

        string[] localSearchDirs =
        [
            Path.Combine(AppPaths.GetBinDirectory(), "curl-impersonate"),
            AppPaths.GetBinDirectory(),
            Path.Combine(AppPaths.GetBaseDirectory(), "tools", "curl-impersonate")
        ];

        foreach (var toolsDir in localSearchDirs)
        {
            if (!Directory.Exists(toolsDir))
            {
                continue;
            }

            foreach (var name in CandidateBinaryNames)
            {
                var candidate = Path.Combine(toolsDir, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                foreach (var name in CandidateBinaryNames)
                {
                    try
                    {
                        var candidate = Path.Combine(dir.Trim(), name);
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch
                    {
                        // Ignore malformed PATH entries.
                    }
                }
            }
        }

        return null;
    }

    public async Task<TlsImpersonationResult> DownloadAsync(
        string url,
        string destinationTempPath,
        IReadOnlyDictionary<string, string>? headers = null,
        string? cookies = null,
        ProxyConfig? proxy = null,
        string? profileOverride = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(url);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationTempPath);

        var exePath = ResolveExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new TlsImpersonationResult(
                false,
                0,
                "curl-impersonate binary not found. Place curl-impersonate.exe inside tools/curl-impersonate/ or configure its path in Settings.");
        }

        var parent = Path.GetDirectoryName(destinationTempPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        var profile = string.IsNullOrWhiteSpace(profileOverride)
            ? (_settings.TlsImpersonationProfile ?? "chrome131").Trim()
            : profileOverride.Trim();

        var configText = BuildStdinConfig(url, destinationTempPath, headers, cookies, proxy);

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        psi.ArgumentList.Add("--silent");
        psi.ArgumentList.Add("--show-error");
        psi.ArgumentList.Add("--fail");
        psi.ArgumentList.Add("--location");
        psi.ArgumentList.Add("--continue-at");
        psi.ArgumentList.Add("-");
        if (!string.IsNullOrWhiteSpace(profile) &&
            exePath.EndsWith("curl-impersonate.exe", StringComparison.OrdinalIgnoreCase))
        {
            psi.ArgumentList.Add("--impersonate");
            psi.ArgumentList.Add(profile);
        }

        psi.ArgumentList.Add("--config");
        psi.ArgumentList.Add("-");

        using var process = Process.Start(psi);
        if (process is null)
        {
            return new TlsImpersonationResult(false, 0, "Failed to launch curl-impersonate process.");
        }

        using var reg = ct.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Process already exited.
            }
        });

        await process.StandardInput.WriteAsync(configText).ConfigureAwait(false);
        await process.StandardInput.FlushAsync(ct).ConfigureAwait(false);
        process.StandardInput.Close();

        var stderrTask = process.StandardError.ReadToEndAsync(ct);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(ct);

        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        _ = await stdoutTask.ConfigureAwait(false);

        if (process.ExitCode != 0)
        {
            var msg = string.IsNullOrWhiteSpace(stderr)
                ? $"curl-impersonate exited with code {process.ExitCode}."
                : $"curl-impersonate failed (code {process.ExitCode}): {stderr.Trim()}";
            _logger?.LogWarning("{Message}", msg);
            return new TlsImpersonationResult(false, 0, msg);
        }

        var size = File.Exists(destinationTempPath) ? new FileInfo(destinationTempPath).Length : 0;
        return new TlsImpersonationResult(true, size, $"Downloaded {size:N0} bytes via curl-impersonate ({profile}).");
    }

    internal static string BuildStdinConfig(
        string url,
        string destinationPath,
        IReadOnlyDictionary<string, string>? headers,
        string? cookies,
        ProxyConfig? proxy)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"url = \"{EscapeCurlConfigValue(url)}\"");
        sb.AppendLine(CultureInfo.InvariantCulture, $"output = \"{EscapeCurlConfigValue(destinationPath)}\"");

        if (headers is not null)
        {
            foreach (var (k, v) in headers)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"header = \"{EscapeCurlConfigValue($"{k}: {v}")}\"");
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(cookies))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"cookie = \"{EscapeCurlConfigValue(cookies)}\"");
        }

        if (proxy is not null && proxy.Type != ProxyType.None && !string.IsNullOrWhiteSpace(proxy.Host) && proxy.Port > 0)
        {
            var scheme = proxy.Type switch
            {
                ProxyType.Https => "https",
                ProxyType.Socks5 => "socks5h",
                _ => "http"
            };
            sb.AppendLine(CultureInfo.InvariantCulture, $"proxy = \"{EscapeCurlConfigValue($"{scheme}://{proxy.Host.Trim()}:{proxy.Port.ToString(CultureInfo.InvariantCulture)}")}\"");
            if (!string.IsNullOrEmpty(proxy.Username))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"proxy-user = \"{EscapeCurlConfigValue($"{proxy.Username}:{proxy.Password ?? string.Empty}")}\"");
            }
        }

        return sb.ToString();
    }

    private static string EscapeCurlConfigValue(string input) =>
        input
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", string.Empty, StringComparison.Ordinal)
            .Replace("\n", string.Empty, StringComparison.Ordinal);
}
