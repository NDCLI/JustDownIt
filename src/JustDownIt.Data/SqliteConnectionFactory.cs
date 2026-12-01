using System.Data;
using Dapper;
using Microsoft.Data.Sqlite;

namespace JustDownIt.Data;

/// <summary>
/// Opens SQLite connections configured in WAL mode and provides jittered exponential-backoff
/// retry handling for transient SQLITE_BUSY / SQLITE_LOCKED contention.
/// </summary>
public sealed class SqliteConnectionFactory
{
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int MaxAttempts = 8;

    private readonly string _connectionString;

    static SqliteConnectionFactory()
    {
        DefaultTypeMap.MatchNamesWithUnderscores = true;
        SqlMapper.AddTypeHandler(new DateTimeOffsetIsoHandler());
        SqlMapper.AddTypeHandler(new NullableDateTimeOffsetIsoHandler());
    }

    public SqliteConnectionFactory(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);

        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            Pooling = true,
            DefaultTimeout = 10
        };

        _connectionString = builder.ToString();
        DatabasePath = fullPath;
    }

    public string DatabasePath { get; }

    public async Task<SqliteConnection> CreateOpenConnectionAsync(CancellationToken ct = default)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            await connection.ExecuteAsync(new CommandDefinition(
                DatabaseConstants.ConnectionPragmasSql,
                cancellationToken: ct)).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<T> ExecuteWithRetryAsync<T>(
        Func<SqliteConnection, Task<T>> operation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            await using var connection = await CreateOpenConnectionAsync(ct).ConfigureAwait(false);
            try
            {
                return await operation(connection).ConfigureAwait(false);
            }
            catch (SqliteException ex) when (IsTransientLock(ex) && attempt < MaxAttempts - 1)
            {
                var delayMs = (25 * (1 << attempt)) + Random.Shared.Next(5, 25);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }

        throw new InvalidOperationException("Unreachable SQLite retry loop termination.");
    }

    public Task ExecuteWithRetryAsync(
        Func<SqliteConnection, Task> operation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(operation);
        return ExecuteWithRetryAsync(async conn =>
        {
            await operation(conn).ConfigureAwait(false);
            return true;
        }, ct);
    }

    private static bool IsTransientLock(SqliteException ex) =>
        ex.SqliteErrorCode is SqliteBusy or SqliteLocked;

    private sealed class DateTimeOffsetIsoHandler : SqlMapper.TypeHandler<DateTimeOffset>
    {
        public override void SetValue(IDbDataParameter parameter, DateTimeOffset value)
        {
            parameter.Value = value.ToUniversalTime().ToString("O");
        }

        public override DateTimeOffset Parse(object value)
        {
            return value switch
            {
                DateTimeOffset dto => dto,
                string text when DateTimeOffset.TryParse(text, out var parsed) => parsed,
                _ => DateTimeOffset.MinValue
            };
        }
    }

    private sealed class NullableDateTimeOffsetIsoHandler : SqlMapper.TypeHandler<DateTimeOffset?>
    {
        public override void SetValue(IDbDataParameter parameter, DateTimeOffset? value)
        {
            parameter.Value = value.HasValue
                ? value.Value.ToUniversalTime().ToString("O")
                : DBNull.Value;
        }

        public override DateTimeOffset? Parse(object value)
        {
            if (value is null || value is DBNull)
            {
                return null;
            }

            return value switch
            {
                DateTimeOffset dto => dto,
                string text when DateTimeOffset.TryParse(text, out var parsed) => parsed,
                _ => null
            };
        }
    }
}
