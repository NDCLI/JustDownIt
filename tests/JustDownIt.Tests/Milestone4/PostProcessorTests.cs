using System;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone4;

public sealed class PostProcessorTests : IDisposable
{
    private readonly string _tempDir;

    public PostProcessorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_PostTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_ScansMovesAndExtractsZipSafely()
    {
        var zipPath = Path.Combine(_tempDir, "bundle.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("nested/hello.txt");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("Hello JustDownIt");
        }

        var moveDir = Path.Combine(_tempDir, "Moved");
        string? capturedExe = null;
        string? capturedArgs = null;

        var processor = new PostProcessor(
            NullLogger<PostProcessor>.Instance,
            (exe, args, _) =>
            {
                capturedExe = exe;
                capturedArgs = args;
                return Task.FromResult(0);
            },
            () => @"C:\MockDefender\MpCmdRun.exe");

        var item = new DownloadItem { Id = "1", FinalPath = zipPath };
        var result = await processor.ExecuteAsync(item, new PostProcessOptions(
            AutoExtractArchives: true,
            ScanWithWindowsDefender: true,
            AutoMoveDirectory: moveDir,
            CompletionAction: PostCompletionAction.None));

        Assert.Equal(@"C:\MockDefender\MpCmdRun.exe", capturedExe);
        Assert.Contains("-Scan -ScanType 3 -File", capturedArgs, StringComparison.Ordinal);
        Assert.True(result.VirusScanExecuted);
        Assert.True(result.VirusScanClean);
        Assert.True(result.Extracted);
        Assert.NotNull(result.FinalPathAfterMove);
        Assert.True(File.Exists(result.FinalPathAfterMove));
        Assert.NotNull(result.ExtractedDirectory);
        Assert.Equal("Hello JustDownIt", await File.ReadAllTextAsync(Path.Combine(result.ExtractedDirectory, "nested", "hello.txt")));
    }

    [Fact]
    public async Task ExecuteAsync_HaltsExtractionAndMoveWhenDefenderDetectsThreat()
    {
        var zipPath = Path.Combine(_tempDir, "suspect.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("payload.txt");
            await using var writer = new StreamWriter(entry.Open());
            await writer.WriteAsync("test");
        }

        var moveDir = Path.Combine(_tempDir, "SafeMoved");
        var processor = new PostProcessor(
            NullLogger<PostProcessor>.Instance,
            (_, _, _) => Task.FromResult(2), // Defender threat exit code
            () => @"C:\MockDefender\MpCmdRun.exe");

        var result = await processor.ExecuteAsync(
            new DownloadItem { Id = "2", FinalPath = zipPath },
            new PostProcessOptions(true, true, moveDir, PostCompletionAction.None));

        Assert.True(result.VirusScanExecuted);
        Assert.False(result.VirusScanClean);
        Assert.False(result.Extracted);
        Assert.False(Directory.Exists(moveDir));
    }
}
