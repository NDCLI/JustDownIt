using System;
using System.IO;
using System.Threading.Tasks;
using JustDownIt.Core.Automation;
using Xunit;

namespace JustDownIt.Tests.Milestone4;

public sealed class BatchUrlExpanderTests : IDisposable
{
    private readonly string _tempDir;

    public BatchUrlExpanderTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_BatchTests_" + Guid.NewGuid().ToString("N"));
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
    public void ExpandPattern_SupportsZeroPaddedNumericStepAndAlphabeticWildcards()
    {
        var expander = new BatchUrlExpander();

        var padded = expander.ExpandPattern("https://example.com/part_[01-50].zip");
        Assert.Equal(50, padded.Count);
        Assert.Equal("https://example.com/part_01.zip", padded[0]);
        Assert.Equal("https://example.com/part_50.zip", padded[^1]);

        var stepped = expander.ExpandPattern("https://example.com/img_[1-10:2].jpg");
        Assert.Equal(5, stepped.Count);
        Assert.Equal("https://example.com/img_1.jpg", stepped[0]);
        Assert.Equal("https://example.com/img_9.jpg", stepped[^1]);

        var alpha = expander.ExpandPattern("https://example.com/vol_[a-e].rar");
        Assert.Equal(5, alpha.Count);
        Assert.Equal("https://example.com/vol_a.rar", alpha[0]);
        Assert.Equal("https://example.com/vol_e.rar", alpha[^1]);

        var multi = expander.ExpandPattern("https://example.com/[a-b]/f_[01-03].bin", maxResults: 4);
        Assert.Equal(4, multi.Count);
    }

    [Fact]
    public async Task ImportFromFileAsync_ParsesCommentsDeduplicatesAndExpands()
    {
        var expander = new BatchUrlExpander();
        var file = Path.Combine(_tempDir, "urls.txt");
        await File.WriteAllTextAsync(file, """
            # Comment line
            https://example.com/part_[01-03].zip

            https://example.com/part_02.zip
            not-a-valid-url
            https://cdn.example.org/movie.mkv
            """);

        var urls = await expander.ImportFromFileAsync(file);
        Assert.Equal(4, urls.Count);
        Assert.Contains("https://cdn.example.org/movie.mkv", urls);
    }
}
