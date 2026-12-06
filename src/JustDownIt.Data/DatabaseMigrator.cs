using Dapper;

namespace JustDownIt.Data;

public sealed class DatabaseMigrator
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public DatabaseMigrator(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task MigrateAsync(CancellationToken ct = default)
    {
        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await conn.ExecuteAsync(new CommandDefinition(
                """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version     INTEGER PRIMARY KEY,
                    name        TEXT NOT NULL,
                    applied_at  TEXT NOT NULL
                );
                """,
                transaction: tx,
                cancellationToken: ct)).ConfigureAwait(false);

            var applied = (await conn.QueryAsync<int>(new CommandDefinition(
                "SELECT version FROM schema_migrations;",
                transaction: tx,
                cancellationToken: ct)).ConfigureAwait(false)).ToHashSet();

            if (!applied.Contains(1))
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    InitialSchemaSql,
                    transaction: tx,
                    cancellationToken: ct)).ConfigureAwait(false);

                await conn.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO schema_migrations (version, name, applied_at) VALUES (@Version, @Name, @AppliedAt);",
                    new
                    {
                        Version = 1,
                        Name = "001_InitialSchema",
                        AppliedAt = DateTimeOffset.UtcNow.ToString("O")
                    },
                    transaction: tx,
                    cancellationToken: ct)).ConfigureAwait(false);
            }

            if (!applied.Contains(2))
            {
                var columns = (await conn.QueryAsync<string>(new CommandDefinition(
                    "SELECT name FROM pragma_table_info('downloads');",
                    transaction: tx,
                    cancellationToken: ct)).ConfigureAwait(false)).ToHashSet(StringComparer.OrdinalIgnoreCase);

                if (!columns.Contains("mirror_urls_json"))
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "ALTER TABLE downloads ADD COLUMN mirror_urls_json TEXT NULL;",
                        transaction: tx,
                        cancellationToken: ct)).ConfigureAwait(false);
                }

                if (!columns.Contains("sequential_mode"))
                {
                    await conn.ExecuteAsync(new CommandDefinition(
                        "ALTER TABLE downloads ADD COLUMN sequential_mode INTEGER NOT NULL DEFAULT 0;",
                        transaction: tx,
                        cancellationToken: ct)).ConfigureAwait(false);
                }

                await conn.ExecuteAsync(new CommandDefinition(
                    "INSERT INTO schema_migrations (version, name, applied_at) VALUES (@Version, @Name, @AppliedAt);",
                    new
                    {
                        Version = 2,
                        Name = "002_MirrorsAndSequential",
                        AppliedAt = DateTimeOffset.UtcNow.ToString("O")
                    },
                    transaction: tx,
                    cancellationToken: ct)).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    private const string InitialSchemaSql = """
        CREATE TABLE IF NOT EXISTS queues (
            id                TEXT PRIMARY KEY,
            name              TEXT NOT NULL UNIQUE,
            max_concurrent    INTEGER NOT NULL DEFAULT 4,
            schedule_enabled  INTEGER NOT NULL DEFAULT 0,
            start_time        TEXT NULL,
            stop_time         TEXT NULL,
            days_mask         INTEGER NOT NULL DEFAULT 127,
            post_action       INTEGER NOT NULL DEFAULT 0,
            is_default        INTEGER NOT NULL DEFAULT 0,
            created_at        TEXT NOT NULL
        );

        INSERT OR IGNORE INTO queues (id, name, max_concurrent, schedule_enabled, start_time, stop_time, days_mask, post_action, is_default, created_at)
        VALUES
            ('main',  'Main Queue',  4, 0, NULL,    NULL,    127, 0, 1, strftime('%Y-%m-%dT%H:%M:%fZ', 'now')),
            ('night', 'Night Queue', 2, 1, '00:00', '06:00', 127, 0, 0, strftime('%Y-%m-%dT%H:%M:%fZ', 'now'));

        CREATE TABLE IF NOT EXISTS downloads (
            id                           TEXT PRIMARY KEY,
            url                          TEXT NOT NULL,
            original_url                 TEXT NOT NULL,
            filename                     TEXT NOT NULL,
            save_directory               TEXT NOT NULL,
            final_path                   TEXT NOT NULL,
            temp_path                    TEXT NOT NULL,
            protocol                     INTEGER NOT NULL,
            status                       INTEGER NOT NULL,
            category                     TEXT NOT NULL DEFAULT 'General',
            queue_id                     TEXT NOT NULL DEFAULT 'main',
            total_bytes                  INTEGER NOT NULL DEFAULT -1,
            downloaded_bytes             INTEGER NOT NULL DEFAULT 0,
            supports_ranges              INTEGER NOT NULL DEFAULT 0,
            etag                         TEXT NULL,
            last_modified                TEXT NULL,
            mime_type                    TEXT NULL,
            headers_json                 TEXT NULL,
            cookies_json                 TEXT NULL,
            auth_type                    INTEGER NOT NULL DEFAULT 0,
            auth_payload                 TEXT NULL,
            proxy_json                   TEXT NULL,
            max_connections              INTEGER NOT NULL DEFAULT 8,
            speed_limit_bps              INTEGER NOT NULL DEFAULT 0,
            expected_hash_algo           TEXT NULL,
            expected_hash_value          TEXT NULL,
            actual_hash_value            TEXT NULL,
            hash_verified                INTEGER NULL,
            media_format_id              TEXT NULL,
            torrent_info_hash            TEXT NULL,
            torrent_selected_files_json  TEXT NULL,
            share_ratio_limit            REAL NULL,
            upload_limit_bps             INTEGER NOT NULL DEFAULT 0,
            error_message                TEXT NULL,
            retry_count                  INTEGER NOT NULL DEFAULT 0,
            created_at                   TEXT NOT NULL,
            started_at                   TEXT NULL,
            completed_at                 TEXT NULL,
            updated_at                   TEXT NOT NULL,
            FOREIGN KEY (queue_id) REFERENCES queues(id) ON DELETE RESTRICT
        );

        CREATE INDEX IF NOT EXISTS ix_downloads_status ON downloads(status);
        CREATE INDEX IF NOT EXISTS ix_downloads_queue_status ON downloads(queue_id, status);
        CREATE INDEX IF NOT EXISTS ix_downloads_category ON downloads(category);

        CREATE TABLE IF NOT EXISTS download_chunks (
            download_id     TEXT NOT NULL,
            chunk_index     INTEGER NOT NULL,
            start_offset    INTEGER NOT NULL,
            end_offset      INTEGER NOT NULL,
            current_offset  INTEGER NOT NULL,
            state           INTEGER NOT NULL,
            updated_at      TEXT NOT NULL,
            PRIMARY KEY (download_id, chunk_index),
            FOREIGN KEY (download_id) REFERENCES downloads(id) ON DELETE CASCADE
        );

        CREATE TABLE IF NOT EXISTS category_rules (
            id                TEXT PRIMARY KEY,
            category_name     TEXT NOT NULL,
            target_directory  TEXT NOT NULL,
            priority          INTEGER NOT NULL DEFAULT 100,
            rule_type         INTEGER NOT NULL,
            pattern           TEXT NOT NULL,
            is_enabled        INTEGER NOT NULL DEFAULT 1
        );

        CREATE TABLE IF NOT EXISTS download_logs (
            id           INTEGER PRIMARY KEY AUTOINCREMENT,
            download_id  TEXT NOT NULL,
            timestamp    TEXT NOT NULL,
            level        TEXT NOT NULL,
            message      TEXT NOT NULL,
            FOREIGN KEY (download_id) REFERENCES downloads(id) ON DELETE CASCADE
        );

        CREATE INDEX IF NOT EXISTS ix_download_logs_download_id ON download_logs(download_id, id DESC);

        CREATE TABLE IF NOT EXISTS app_settings (
            key         TEXT PRIMARY KEY,
            value       TEXT NOT NULL,
            updated_at  TEXT NOT NULL
        );
        """;
}
