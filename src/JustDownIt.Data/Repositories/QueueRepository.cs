using Dapper;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Data.Repositories;

public sealed class QueueRepository : IQueueRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public QueueRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task<IReadOnlyList<DownloadQueue>> GetAllAsync(CancellationToken ct = default)
    {
        return _connectionFactory.ExecuteWithRetryAsync<IReadOnlyList<DownloadQueue>>(async conn =>
        {
            var rows = await conn.QueryAsync<DownloadQueue>(new CommandDefinition(
                "SELECT * FROM queues ORDER BY is_default DESC, name ASC;",
                cancellationToken: ct)).ConfigureAwait(false);
            return rows.AsList();
        }, ct);
    }

    public Task UpsertAsync(DownloadQueue queue, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(queue);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO queues (
                    id, name, max_concurrent, schedule_enabled, start_time, stop_time, days_mask, post_action, is_default, created_at
                )
                VALUES (
                    @Id, @Name, @MaxConcurrent, @ScheduleEnabled, @StartTime, @StopTime, @DaysMask, @PostAction, @IsDefault, @CreatedAt
                )
                ON CONFLICT(id) DO UPDATE SET
                    name = excluded.name,
                    max_concurrent = excluded.max_concurrent,
                    schedule_enabled = excluded.schedule_enabled,
                    start_time = excluded.start_time,
                    stop_time = excluded.stop_time,
                    days_mask = excluded.days_mask,
                    post_action = excluded.post_action,
                    is_default = excluded.is_default;
                """,
                queue,
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task DeleteAsync(string queueId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(queueId);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM queues WHERE id = @QueueId AND is_default = 0;",
                new { QueueId = queueId },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }
}
