using Dapper;
using JustDownIt.Core.Abstractions;

namespace JustDownIt.Data.Repositories;

public sealed class SettingsRepository : ISettingsRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public SettingsRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task<string?> GetAsync(string key, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            return await conn.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
                "SELECT value FROM app_settings WHERE key = @Key;",
                new { Key = key },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task SetAsync(string key, string value, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO app_settings (key, value, updated_at)
                VALUES (@Key, @Value, @UpdatedAt)
                ON CONFLICT(key) DO UPDATE SET
                    value = excluded.value,
                    updated_at = excluded.updated_at;
                """,
                new
                {
                    Key = key,
                    Value = value,
                    UpdatedAt = DateTimeOffset.UtcNow.ToString("O")
                },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task<IReadOnlyDictionary<string, string>> GetAllAsync(CancellationToken ct = default)
    {
        return _connectionFactory.ExecuteWithRetryAsync<IReadOnlyDictionary<string, string>>(async conn =>
        {
            var rows = await conn.QueryAsync<(string Key, string Value)>(new CommandDefinition(
                "SELECT key, value FROM app_settings;",
                cancellationToken: ct)).ConfigureAwait(false);
            return rows.ToDictionary(static r => r.Key, static r => r.Value, StringComparer.Ordinal);
        }, ct);
    }
}
