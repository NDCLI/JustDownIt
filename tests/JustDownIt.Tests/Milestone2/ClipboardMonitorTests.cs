using System;
using System.Collections.Generic;
using System.Threading;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone2;

public sealed class ClipboardMonitorTests
{
    [Fact]
    public void ClipboardUrlParser_ExtractsDistinctMultiProtocolUrlsAndIgnoresProse()
    {
        const string sample = """
            Download these:
            (https://cdn.example.com/archive.zip),
            http://mirror.example.org/file.iso;
            ftp://ftp.example.com/pub/release.tar.gz
            sftp://sftp.example.com/data/backup.7z
            magnet:?xt=urn:btih:0123456789ABCDEF0123456789ABCDEF01234567&dn=Ubuntu
            Duplicate: https://cdn.example.com/archive.zip
            Not a link: just some plain text.
            """;

        var urls = ClipboardUrlParser.ExtractDownloadableUrls(sample);

        Assert.Equal(5, urls.Count);
        Assert.Contains("https://cdn.example.com/archive.zip", urls);
        Assert.Contains("http://mirror.example.org/file.iso", urls);
        Assert.Contains("ftp://ftp.example.com/pub/release.tar.gz", urls);
        Assert.Contains("sftp://sftp.example.com/data/backup.7z", urls);
        Assert.Contains(urls, static u => u.StartsWith("magnet:?xt=urn:btih:0123456789ABCDEF", StringComparison.Ordinal));
    }

    [Fact]
    public void ClipboardMonitorService_AttachesMessageOnlyWindowAndDeduplicatesUpdates()
    {
        Exception? threadException = null;
        var detectedEvents = new List<ClipboardUrlDetectedEventArgs>();
        var started = false;
        var stopped = false;

        var staThread = new Thread(() =>
        {
            try
            {
                using var service = new ClipboardMonitorService(
                    NullLogger<ClipboardMonitorService>.Instance,
                    static () => null);

                service.UrlsDetected += (_, args) => detectedEvents.Add(args);

                service.Start();
                started = service.IsMonitoring;

                service.ProcessClipboardText("https://example.com/a.zip");
                service.ProcessClipboardText("https://example.com/a.zip"); // duplicate ignored
                service.ProcessClipboardText("plain text without url");
                service.ProcessClipboardText("https://example.com/b.zip");

                service.Stop();
                stopped = !service.IsMonitoring;
            }
            catch (Exception ex)
            {
                threadException = ex;
            }
        });

        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join(TimeSpan.FromSeconds(10));

        Assert.Null(threadException);
        Assert.True(started);
        Assert.True(stopped);
        Assert.Equal(2, detectedEvents.Count);
        Assert.Equal("https://example.com/a.zip", detectedEvents[0].Urls[0]);
        Assert.Equal("https://example.com/b.zip", detectedEvents[1].Urls[0]);
    }
}
