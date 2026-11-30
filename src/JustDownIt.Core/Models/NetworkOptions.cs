using System.Globalization;
using System.Net;

namespace JustDownIt.Core.Models;

public sealed record ProxyConfig(
    ProxyType Type,
    string Host,
    int Port,
    string? Username = null,
    string? Password = null)
{
    public IWebProxy? ToWebProxy()
    {
        if (Type == ProxyType.None || string.IsNullOrWhiteSpace(Host) || Port <= 0)
        {
            return null;
        }

        var scheme = Type switch
        {
            ProxyType.Http => "http",
            ProxyType.Https => "https",
            ProxyType.Socks5 => "socks5",
            _ => "http"
        };

        var uri = new Uri($"{scheme}://{Host.Trim()}:{Port.ToString(CultureInfo.InvariantCulture)}");
        var proxy = new WebProxy(uri)
        {
            BypassProxyOnLocal = false
        };

        if (!string.IsNullOrEmpty(Username))
        {
            proxy.Credentials = new NetworkCredential(Username, Password ?? string.Empty);
        }

        return proxy;
    }
}

public sealed record AuthConfig(
    AuthType Type,
    string? Username = null,
    string? PasswordOrToken = null,
    string? PrivateKeyPath = null,
    string? Passphrase = null);
