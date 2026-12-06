using Dapper;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;
using JustDownIt.Core.Security;

namespace JustDownIt.Data.Repositories;

public sealed class DownloadRepository : IDownloadRepository
{
    private readonly SqliteConnectionFactory _connectionFactory;

    public DownloadRepository(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public Task<DownloadItem?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            var item = await conn.QuerySingleOrDefaultAsync<DownloadItem>(new CommandDefinition(
                "SELECT * FROM downloads WHERE id = @Id;",
                new { Id = id },
                cancellationToken: ct)).ConfigureAwait(false);
            if (item is not null)
            {
                UnprotectSecrets(item);
            }

            return item;
        }, ct);
    }

    public Task<IReadOnlyList<DownloadItem>> GetAllAsync(CancellationToken ct = default)
    {
        return _connectionFactory.ExecuteWithRetryAsync<IReadOnlyList<DownloadItem>>(async conn =>
        {
            var rows = await conn.QueryAsync<DownloadItem>(new CommandDefinition(
                "SELECT * FROM downloads ORDER BY created_at DESC;",
                cancellationToken: ct)).ConfigureAwait(false);
            var list = rows.AsList();
            foreach (var row in list)
            {
                UnprotectSecrets(row);
            }

            return list;
        }, ct);
    }

    public Task UpsertAsync(DownloadItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);

        var storageCopy = item.ShallowClone();
        storageCopy.AuthPayload = SecretProtector.Protect(storageCopy.AuthPayload);
        storageCopy.CookiesJson = SecretProtector.Protect(storageCopy.CookiesJson);
        storageCopy.ProxyJson = SecretProtector.Protect(storageCopy.ProxyJson);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO downloads (
                    id, url, original_url, filename, save_directory, final_path, temp_path,
                    protocol, status, category, queue_id, total_bytes, downloaded_bytes,
                    supports_ranges, etag, last_modified, mime_type, headers_json, cookies_json,
                    auth_type, auth_payload, proxy_json, max_connections, speed_limit_bps,
                    expected_hash_algo, expected_hash_value, actual_hash_value, hash_verified,
                    media_format_id, torrent_info_hash, torrent_selected_files_json,
                    mirror_urls_json, sequential_mode,
                    share_ratio_limit, upload_limit_bps, error_message, retry_count,
                    created_at, started_at, completed_at, updated_at
                )
                VALUES (
                    @Id, @Url, @OriginalUrl, @Filename, @SaveDirectory, @FinalPath, @TempPath,
                    @Protocol, @Status, @Category, @QueueId, @TotalBytes, @DownloadedBytes,
                    @SupportsRanges, @ETag, @LastModified, @MimeType, @HeadersJson, @CookiesJson,
                    @AuthType, @AuthPayload, @ProxyJson, @MaxConnections, @SpeedLimitBps,
                    @ExpectedHashAlgo, @ExpectedHashValue, @ActualHashValue, @HashVerified,
                    @MediaFormatId, @TorrentInfoHash, @TorrentSelectedFilesJson,
                    @MirrorUrlsJson, @SequentialMode,
                    @ShareRatioLimit, @UploadLimitBps, @ErrorMessage, @RetryCount,
                    @CreatedAt, @StartedAt, @CompletedAt, @UpdatedAt
                )
                ON CONFLICT(id) DO UPDATE SET
                    url = excluded.url,
                    original_url = excluded.original_url,
                    filename = excluded.filename,
                    save_directory = excluded.save_directory,
                    final_path = excluded.final_path,
                    temp_path = excluded.temp_path,
                    protocol = excluded.protocol,
                    status = excluded.status,
                    category = excluded.category,
                    queue_id = excluded.queue_id,
                    total_bytes = excluded.total_bytes,
                    downloaded_bytes = excluded.downloaded_bytes,
                    supports_ranges = excluded.supports_ranges,
                    etag = excluded.etag,
                    last_modified = excluded.last_modified,
                    mime_type = excluded.mime_type,
                    headers_json = excluded.headers_json,
                    cookies_json = excluded.cookies_json,
                    auth_type = excluded.auth_type,
                    auth_payload = excluded.auth_payload,
                    proxy_json = excluded.proxy_json,
                    max_connections = excluded.max_connections,
                    speed_limit_bps = excluded.speed_limit_bps,
                    expected_hash_algo = excluded.expected_hash_algo,
                    expected_hash_value = excluded.expected_hash_value,
                    actual_hash_value = excluded.actual_hash_value,
                    hash_verified = excluded.hash_verified,
                    media_format_id = excluded.media_format_id,
                    torrent_info_hash = excluded.torrent_info_hash,
                    torrent_selected_files_json = excluded.torrent_selected_files_json,
                    mirror_urls_json = excluded.mirror_urls_json,
                    sequential_mode = excluded.sequential_mode,
                    share_ratio_limit = excluded.share_ratio_limit,
                    upload_limit_bps = excluded.upload_limit_bps,
                    error_message = excluded.error_message,
                    retry_count = excluded.retry_count,
                    started_at = excluded.started_at,
                    completed_at = excluded.completed_at,
                    updated_at = excluded.updated_at;
                """,
                storageCopy,
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    private static void UnprotectSecrets(DownloadItem item)
    {
        item.AuthPayload = SecretProtector.Unprotect(item.AuthPayload);
        item.CookiesJson = SecretProtector.Unprotect(item.CookiesJson);
        item.ProxyJson = SecretProtector.Unprotect(item.ProxyJson);
    }

    public Task UpdateProgressAsync(
        string downloadId,
        long downloadedBytes,
        DownloadStatus status,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                UPDATE downloads
                SET downloaded_bytes = @DownloadedBytes,
                    status = @Status,
                    updated_at = @UpdatedAt
                WHERE id = @DownloadId
                  AND status NOT IN (7, 8, 9);
                """,
                new
                {
                    DownloadId = downloadId,
                    DownloadedBytes = downloadedBytes,
                    Status = (int)status,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task DeleteAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM downloads WHERE id = @DownloadId;",
                new { DownloadId = downloadId },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task SaveChunksAsync(
        string downloadId,
        IReadOnlyList<DownloadChunk> chunks,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);
        ArgumentNullException.ThrowIfNull(chunks);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);

            await conn.ExecuteAsync(new CommandDefinition(
                "DELETE FROM download_chunks WHERE download_id = @DownloadId;",
                new { DownloadId = downloadId },
                transaction: tx,
                cancellationToken: ct)).ConfigureAwait(false);

            if (chunks.Count > 0)
            {
                await conn.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO download_chunks (
                        download_id, chunk_index, start_offset, end_offset, current_offset, state, updated_at
                    )
                    VALUES (
                        @DownloadId, @ChunkIndex, @StartOffset, @EndOffset, @CurrentOffset, @State, @UpdatedAt
                    );
                    """,
                    chunks,
                    transaction: tx,
                    cancellationToken: ct)).ConfigureAwait(false);
            }

            await tx.CommitAsync(ct).ConfigureAwait(false);
        }, ct);
    }

    public Task<IReadOnlyList<DownloadChunk>> GetChunksAsync(string downloadId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        return _connectionFactory.ExecuteWithRetryAsync<IReadOnlyList<DownloadChunk>>(async conn =>
        {
            var rows = await conn.QueryAsync<DownloadChunk>(new CommandDefinition(
                "SELECT * FROM download_chunks WHERE download_id = @DownloadId ORDER BY chunk_index ASC;",
                new { DownloadId = downloadId },
                cancellationToken: ct)).ConfigureAwait(false);
            return rows.AsList();
        }, ct);
    }

    public Task AppendLogAsync(
        string downloadId,
        string level,
        string message,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO download_logs (download_id, timestamp, level, message)
                VALUES (@DownloadId, @Timestamp, @Level, @Message);
                """,
                new
                {
                    DownloadId = downloadId,
                    Timestamp = DateTimeOffset.UtcNow,
                    Level = string.IsNullOrWhiteSpace(level) ? "Info" : level,
                    Message = message ?? string.Empty
                },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task<IReadOnlyList<DownloadLogEntry>> GetLogsAsync(
        string downloadId,
        int limit = 200,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(downloadId);

        return _connectionFactory.ExecuteWithRetryAsync<IReadOnlyList<DownloadLogEntry>>(async conn =>
        {
            var rows = await conn.QueryAsync<DownloadLogEntry>(new CommandDefinition(
                """
                SELECT * FROM download_logs
                WHERE download_id = @DownloadId
                ORDER BY id DESC
                LIMIT @Limit;
                """,
                new { DownloadId = downloadId, Limit = Math.Clamp(limit, 1, 2000) },
                cancellationToken: ct)).ConfigureAwait(false);
            return rows.AsList();
        }, ct);
    }

    public Task PruneOldLogsAsync(int maxLogsPerDownload = 500, CancellationToken ct = default)
    {
        var keep = Math.Clamp(maxLogsPerDownload, 50, 5000);
        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                """
                DELETE FROM download_logs
                WHERE id IN (
                    SELECT id FROM (
                        SELECT id,
                               ROW_NUMBER() OVER (PARTITION BY download_id ORDER BY id DESC) AS rn
                        FROM download_logs
                    )
                    WHERE rn > @Keep
                );
                """,
                new { Keep = keep },
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }

    public Task CheckpointWalAsync(CancellationToken ct = default)
    {
        return _connectionFactory.ExecuteWithRetryAsync(async conn =>
        {
            await conn.ExecuteAsync(new CommandDefinition(
                "PRAGMA wal_checkpoint(TRUNCATE);",
                cancellationToken: ct)).ConfigureAwait(false);
        }, ct);
    }
}
