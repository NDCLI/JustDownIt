namespace JustDownIt.NativeHost;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        await using var input = Console.OpenStandardInput();
        await using var output = Console.OpenStandardOutput();
        var bridge = new NamedPipeBridgeClient();

        try
        {
            while (!cts.Token.IsCancellationRequested)
            {
                var frame = await NativeMessageFraming.ReadFrameAsync(input, cts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    break;
                }

                var response = await bridge.SendAndReceiveAsync(frame, cts.Token).ConfigureAwait(false);
                await NativeMessageFraming.WriteFrameAsync(output, response, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown.
        }

        return 0;
    }
}
