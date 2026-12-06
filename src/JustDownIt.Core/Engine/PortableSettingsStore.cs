using System.Text.Json;
using System.Text.Json.Nodes;
using JustDownIt.Core.Models;
using JustDownIt.Core.Security;

namespace JustDownIt.Core.Engine;

/// <summary>
/// Portable-first JSON settings store writing atomically to config.json beside the executable.
/// </summary>
public sealed class PortableSettingsStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _configPath;

    public PortableSettingsStore(string? configFilePath = null)
    {
        _configPath = string.IsNullOrWhiteSpace(configFilePath)
            ? AppPaths.GetConfigFilePath()
            : Path.GetFullPath(configFilePath);
    }

    public string ConfigPath => _configPath;

    public async Task<PortableSettings> LoadAsync(CancellationToken ct = default)
    {
        if (!File.Exists(_configPath))
        {
            return new PortableSettings();
        }

        await using var stream = new FileStream(
            _configPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            4096,
            FileOptions.Asynchronous);

        var loaded = await JsonSerializer.DeserializeAsync<PortableSettings>(stream, SerializerOptions, ct)
            .ConfigureAwait(false);
        if (loaded is null)
        {
            return new PortableSettings();
        }

        loaded.RemoteWebApiKey = SecretProtector.Unprotect(loaded.RemoteWebApiKey) ?? string.Empty;
        loaded.DebridApiKey = SecretProtector.Unprotect(loaded.DebridApiKey) ?? string.Empty;
        return loaded;
    }

    public async Task SaveAsync(PortableSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var directory = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var jsonNode = JsonSerializer.SerializeToNode(settings, SerializerOptions) as JsonObject
            ?? new JsonObject();
        if (!string.IsNullOrEmpty(settings.RemoteWebApiKey))
        {
            jsonNode["remoteWebApiKey"] = SecretProtector.Protect(settings.RemoteWebApiKey);
        }

        if (!string.IsNullOrEmpty(settings.DebridApiKey))
        {
            jsonNode["debridApiKey"] = SecretProtector.Protect(settings.DebridApiKey);
        }

        var tempPath = _configPath + ".tmp";
        await using (var stream = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            4096,
            FileOptions.Asynchronous))
        {
            await JsonSerializer.SerializeAsync(stream, jsonNode, SerializerOptions, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(tempPath, _configPath, overwrite: true);
    }
}
