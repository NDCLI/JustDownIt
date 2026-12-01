using System.Buffers;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using Renci.SshNet;
using SshProxyType = Renci.SshNet.ProxyTypes;

namespace JustDownIt.Core.Protocols;

public sealed class SftpProtocolHandler : IDownloadProtocolHandler
{
    private const int ReadBufferSize = 65_536;

    public DownloadProtocol Protocol => DownloadProtocol.Sftp;

    public bool CanHandle(Uri uri) =>
        uri is not null && string.Equals(uri.Scheme, "sftp", StringComparison.OrdinalIgnoreCase);

    public async Task<ProbeResult> ProbeAsync(DownloadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var uri = new Uri(request.Url, UriKind.Absolute);
        using var client = CreateSftpClient(uri, request.Auth, request.Proxy);
        await client.ConnectAsync(ct).ConfigureAwait(false);

        var remotePath = Uri.UnescapeDataString(uri.AbsolutePath);
        var attrs = await Task.Run(() => client.GetAttributes(remotePath), ct).ConfigureAwait(false);
        var name = !string.IsNullOrWhiteSpace(request.Filename)
            ? request.Filename
            : Path.GetFileName(remotePath);

        return new ProbeResult(
            TotalBytes: attrs.Size,
            SupportsRanges: attrs.Size > 0,
            SuggestedFilename: string.IsNullOrWhiteSpace(name) ? "download.bin" : name,
            ETag: null,
            LastModified: attrs.LastWriteTimeUtc.ToString("R"),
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
                await ExecuteSftpAttemptAsync(lease, context, ct).ConfigureAwait(false);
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
                await context.LogAsync("Warning", $"SFTP transient error ({ex.Message}); retrying in {delayMs} ms.").ConfigureAwait(false);
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                context.Coordinator.ResetUnflushed(lease.ChunkIndex);
                context.Coordinator.MarkFailed(lease.ChunkIndex);
                await context.LogAsync("Error", $"SFTP download failed: {ex.Message}").ConfigureAwait(false);
                throw;
            }
        }
    }

    private static async Task ExecuteSftpAttemptAsync(SegmentLease lease, DownloadTaskContext context, CancellationToken ct)
    {
        var uri = new Uri(context.GetCurrentUrl(), UriKind.Absolute);
        var remotePath = Uri.UnescapeDataString(uri.AbsolutePath);

        using var client = CreateSftpClient(uri, context.GetAuth(), context.GetProxy());
        await client.ConnectAsync(ct).ConfigureAwait(false);

        if (!context.Coordinator.TryGetCurrentRange(lease.ChunkIndex, out var startFrom, out _))
        {
            return;
        }

        await using var stream = client.OpenRead(remotePath);
        if (startFrom > 0 && stream.CanSeek)
        {
            stream.Seek(startFrom, SeekOrigin.Begin);
        }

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

    private static SftpClient CreateSftpClient(Uri uri, AuthConfig? auth, ProxyConfig? proxy)
    {
        var port = uri.Port > 0 ? uri.Port : 22;
        var username = auth?.Username ?? (!string.IsNullOrEmpty(uri.UserInfo) ? uri.UserInfo.Split(':')[0] : "anonymous");

        AuthenticationMethod authMethod = auth?.Type == AuthType.SshKey && !string.IsNullOrWhiteSpace(auth.PrivateKeyPath)
            ? new PrivateKeyAuthenticationMethod(
                username,
                string.IsNullOrEmpty(auth.Passphrase)
                    ? new PrivateKeyFile(auth.PrivateKeyPath)
                    : new PrivateKeyFile(auth.PrivateKeyPath, auth.Passphrase))
            : new PasswordAuthenticationMethod(username, auth?.PasswordOrToken ?? string.Empty);

        var sshProxyType = proxy?.Type switch
        {
            Models.ProxyType.Http or Models.ProxyType.Https => SshProxyType.Http,
            Models.ProxyType.Socks5 => SshProxyType.Socks5,
            _ => SshProxyType.None
        };

        ConnectionInfo connectionInfo = sshProxyType != SshProxyType.None && proxy is not null
            ? new ConnectionInfo(
                uri.Host,
                port,
                username,
                sshProxyType,
                proxy.Host,
                proxy.Port,
                proxy.Username ?? string.Empty,
                proxy.Password ?? string.Empty,
                authMethod)
            : new ConnectionInfo(uri.Host, port, username, authMethod);

        return new SftpClient(connectionInfo);
    }
}
