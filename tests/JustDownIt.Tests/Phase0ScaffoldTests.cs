using System.IO;
using JustDownIt.Core;
using JustDownIt.Data;
using JustDownIt.WebApi;
using Xunit;

namespace JustDownIt.Tests;

public sealed class Phase0ScaffoldTests
{
    [Fact]
    public void AppPaths_ResolvesPortableFilesRelativeToBaseDirectory()
    {
        var baseDir = Path.Combine(Path.GetTempPath(), "JustDownItPortableTest");

        Assert.Equal(Path.Combine(baseDir, "config.json"), AppPaths.GetConfigFilePath(baseDir));
        Assert.Equal(Path.Combine(baseDir, "justdownit.db"), AppPaths.GetDatabaseFilePath(baseDir));
        Assert.Equal(Path.Combine(baseDir, "bin", "yt-dlp.exe"), AppPaths.GetYtDlpPath(baseDir));
        Assert.Equal(Path.Combine(baseDir, "bin", "ffmpeg.exe"), AppPaths.GetFfmpegPath(baseDir));
    }

    [Fact]
    public void RemoteWebHostOptions_IsDisabledByDefault()
    {
        var options = new RemoteWebHostOptions();

        Assert.False(options.Enabled);
        Assert.Equal(17890, options.Port);
    }

    [Fact]
    public void DatabaseConstants_EnablesWalModeAndBusyTimeout()
    {
        Assert.Equal("justdownit.db", DatabaseConstants.DefaultDatabaseFileName);
        Assert.Contains("journal_mode = WAL", DatabaseConstants.ConnectionPragmasSql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("busy_timeout = 10000", DatabaseConstants.ConnectionPragmasSql, StringComparison.OrdinalIgnoreCase);
    }
}
