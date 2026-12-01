using System.Buffers;
using System.Net;
using FluentFTP;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Protocols;

public sealed class FtpProtocolHandler : IDownloadProtocolHandler
{
    private const int ReadBufferSize = 65_536;

    public DownloadProtocol Protocol => DownloadProtocol.Ftp;

    public bool CanHandle(Uri uri) =>
        uri is not null &&
        (string.Equals(uri.Scheme, "ftp", StringComparison.OrdinalIgnoreCase) ||
         string.Equals(uri.Scheme, "ftps", StringComparison.OrdinalIgnoreCase));

    public async Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var uri = new Uri(request.Url, UriKind.Absolute);
        await using var client = CreateFtpClient(uri, request.Auth);
        await client.Connect(ct).ConfigureAwait(false);

        var remotePath = Uri.UnescapeDataString(uri.AbsolutePath);
        var size = await client.GetFileSize(remotePath, -1, ct).ConfigureAwait(false);
        var name = !string.IsNullOrWhiteSpace(request.Filename)
            ? request.Filename
            : Path.GetFileName(remotePath);

        return new ProbeResult(
            TotalBytes: size,
            SupportsRanges: size > 0,
            SuggestedFilename: string.IsNullOrWhiteSpace(name) ? "download.bin" : name,
            ETag: null,
            LastModified: null,
            MimeType: null,
            FinalUrl: request.Url);
    }

    public async Task DownloadAsync(DownloadTaskContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!context.Coordinator.TryAcquireNextSegment(out var lease) || lease is null)
        {
            return;
        }

        var attempt = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                await ExecuteFtpAttemptAsync(lease, context, ct).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < context.MaxRetries)
            {
                attempt++;
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);
                var delayMs = Math.Min(30_000, context.BaseRetryDelayMs * (1 << Math.Min(attempt - 1, 8)));
                await context.LogAsync("Warning", $"FTP transient error ({ex.Message}); retrying in {delayMs} ms.").ConfigureAwait(false);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);
                context.Coordinator.MarkFailed(lease.ChunkIndex);
                await context.LogAsync("Error", $"FTP download failed: {ex.Message}").ConfigureAwait(false);
                throw;
            }
        }
    }

    private static async Task ExecuteFtpAttemptAsync(SegmentLease lease, DownloadTaskContext context, CancellationToken ct)
    {
        var uri = new Uri(context.GetCurrentUrl(), UriKind.Absolute);
        var remotePath = Uri.UnescapeDataString(uri.AbsolutePath);

        await using var client = CreateFtpClient(uri, context.GetAuth());
        await client.Connect(ct).ConfigureAwait(false);

        if (!context.Coordinator.TryGetCurrentRange(lease.ChunkIndex, out var startFrom, out _))
        {
            return;
        }

        await using var stream = await client.OpenRead(remotePath, FtpDataType.Binary, startFrom, 0, ct)
            .ConfigureAwait(false);

        await using var bufferedWriter = context.FileWriter.CreateBufferedWriter(
            context.BufferFlushSizeBytes,
            newCommittedOffset => context.Coordinator.MarkFlushed(lease.ChunkIndex, newCommittedOffset));

        var buffer = ArrayPool<byte>.Shared.Rent(ReadBufferSize);
        try
        {
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(0, ReadBufferSize), ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                if (!context.Coordinator.TryClaimBytes(lease.ChunkIndex, read, out var accepted, out var writeOffset, out var reachedEnd))
                {
                    break;
                }

                await context.BandwidthLimiter.ThrottleAsync(context.Item.Id, accepted, ct).ConfigureAwait(false);
                await bufferedWriter.AppendAsync(writeOffset, buffer.AsMemory(0, accepted), ct).ConfigureAwait(false);
                context.ReportLiveBytes(accepted);

                if (reachedEnd)
                {
                    break;
                }
            }

            await bufferedWriter.FlushAsync(ct).ConfigureAwait(false);
            context.Coordinator.MarkCompleted(lease.ChunkIndex);
        }
        catch (OperationCanceledException)
        {
            await bufferedWriter.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static AsyncFtpClient CreateFtpClient(Uri uri, AuthConfig? auth)
    {
        var port = uri.Port > 0 ? uri.Port : 21;
        var credentials = auth is not null && !string.IsNullOrEmpty(auth.Username)
            ? new NetworkCredential(auth.Username, auth.PasswordOrToken ?? string.Empty)
            : new NetworkCredential("anonymous", "justdownit@local");

        var client = new AsyncFtpClient(uri.Host, credentials, port);
        if (string.Equals(uri.Scheme, "ftps", StringComparison.OrdinalIgnoreCase))
        {
            client.Config.EncryptionMode = FtpEncryptionMode.Explicit;
        }

        return client;
    }
}
