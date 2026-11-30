namespace JustDownIt.WebApi;

/// <summary>
/// Configuration for the optional LAN Remote Web UI and REST/SignalR API.
/// Disabled by default to preserve zero-overhead idle operation.
/// </summary>
public sealed class RemoteWebHostOptions
{
    public bool Enabled { get; set; }
    public string BindAddress { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 17890;
    public string ApiKey { get; set; } = string.Empty;
}
