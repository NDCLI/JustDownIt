using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace JustDownIt.NativeHost;

public sealed class NamedPipeBridgeClient
{
    public const string DefaultPipeName = "JustDownItPipe";

    private readonly string _pipeName;
    private readonly bool _autoLaunchDesktop;

    public NamedPipeBridgeClient(string pipeName = DefaultPipeName, bool autoLaunchDesktop = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pipeName);
        _pipeName = pipeName;
        _autoLaunchDesktop = autoLaunchDesktop;
    }

    public async Task<string> SendAndReceiveAsync(string requestJson, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(requestJson);

        var isPing = requestJson.Contains("\"ping\"", StringComparison.OrdinalIgnoreCase);
        var pipe = await TryConnectAsync(timeoutMs: 300, ct).ConfigureAwait(false);
        if (pipe is null && !isPing && _autoLaunchDesktop && TryLaunchDesktopMinimized())
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (pipe is null && DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                pipe = await TryConnectAsync(timeoutMs: 250, ct).ConfigureAwait(false);
            }
        }

        if (pipe is null)
        {
            return JsonSerializer.Serialize(new
            {
                type = "error",
                code = "PIPE_UNAVAILABLE",
                message = "JustDownIt Desktop application could not be reached."
            });
        }

        await using (pipe)
        {
            await NativeMessageFraming.WriteFrameAsync(pipe, requestJson, ct).ConfigureAwait(false);
            var response = await NativeMessageFraming.ReadFrameAsync(pipe, ct).ConfigureAwait(false);
            return response ?? JsonSerializer.Serialize(new
            {
                type = "error",
                code = "EMPTY_RESPONSE",
                message = "Desktop IPC server closed the connection without a response."
            });
        }
    }

    private async Task<NamedPipeClientStream?> TryConnectAsync(int timeoutMs, CancellationToken ct)
    {
        var client = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await client.ConnectAsync(timeoutMs, ct).ConfigureAwait(false);
            return client;
        }
        catch (TimeoutException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return null;
        }
        catch (IOException)
        {
            await client.DisposeAsync().ConfigureAwait(false);
            return null;
        }
    }

    private static bool TryLaunchDesktopMinimized()
    {
        var desktopExe = Path.Combine(AppContext.BaseDirectory, "JustDownIt.exe");
        if (!File.Exists(desktopExe))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = desktopExe,
                Arguments = "--minimized",
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true
            });
            return true;
        }
        catch
        {
            return false;
        }
    }
}
