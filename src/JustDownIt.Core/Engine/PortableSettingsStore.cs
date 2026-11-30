using System.Text.Json;
using JustDownIt.Core.Models;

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
        return loaded ?? new PortableSettings();
    }

    public async Task SaveAsync(PortableSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var directory = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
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
            await JsonSerializer.SerializeAsync(stream, settings, SerializerOptions, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        File.Move(tempPath, _configPath, overwrite: true);
    }
}
