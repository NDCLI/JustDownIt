using System.Text.Json;
using JustDownIt.Desktop.Services;
using Xunit;

namespace JustDownIt.Tests.Milestone5;

public sealed class NativeMessagingManifestTests
{
    [Fact]
    public void Installer_BuildsValidChromiumAndFirefoxManifests()
    {
        var installer = new NativeMessagingInstaller();

        var chromium = installer.BuildChromiumManifestJson(@"C:\JustDownIt\JustDownIt.NativeHost.exe", "abcdefghijklmnop");
        using (var doc = JsonDocument.Parse(chromium))
        {
            Assert.Equal(NativeMessagingInstaller.HostName, doc.RootElement.GetProperty("name").GetString());
            Assert.Equal("stdio", doc.RootElement.GetProperty("type").GetString());
            var origin = doc.RootElement.GetProperty("allowed_origins")[0].GetString();
            Assert.Equal("chrome-extension://abcdefghijklmnop/", origin);
        }

        var firefox = installer.BuildFirefoxManifestJson(@"C:\JustDownIt\JustDownIt.NativeHost.exe", "justdownit@justdownit.local");
        using (var doc = JsonDocument.Parse(firefox))
        {
            var ext = doc.RootElement.GetProperty("allowed_extensions")[0].GetString();
            Assert.Equal("justdownit@justdownit.local", ext);
        }
    }
}
