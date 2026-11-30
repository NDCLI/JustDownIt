using System;
using System.IO;
using System.Threading.Tasks;
using JustDownIt.NativeHost;
using Xunit;

namespace JustDownIt.Tests.Milestone5;

public sealed class NativeMessagingFramingTests
{
    [Fact]
    public async Task WriteAndReadFrame_RoundTripsLittleEndianUtf8Payload()
    {
        await using var ms = new MemoryStream();
        const string payload = """{"type":"add_download","filename":"Tài liệu 4K.mp4"}""";

        await NativeMessageFraming.WriteFrameAsync(ms, payload);
        ms.Position = 0;

        var read = await NativeMessageFraming.ReadFrameAsync(ms);
        Assert.Equal(payload, read);

        // Clean EOF returns null.
        Assert.Null(await NativeMessageFraming.ReadFrameAsync(ms));
    }

    [Fact]
    public async Task ReadFrameAsync_RejectsOversizedOrTruncatedFrames()
    {
        await using var oversized = new MemoryStream([0x01, 0x00, 0x20, 0x00]); // 2 MB > 1 MB
        await Assert.ThrowsAsync<InvalidDataException>(() => NativeMessageFraming.ReadFrameAsync(oversized));

        await using var truncatedHeader = new MemoryStream([0x05, 0x00]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => NativeMessageFraming.ReadFrameAsync(truncatedHeader));
    }
}
