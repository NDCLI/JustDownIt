using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Automation;
using JustDownIt.Core.Models;
using Xunit;

namespace JustDownIt.Tests.Milestone4;

public sealed class CategorizationServiceTests
{
    private sealed class StubRuleRepo : ICategoryRuleRepository
    {
        public List<CategoryRule> Rules { get; } = [];
        public Task<IReadOnlyList<CategoryRule>> GetAllAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<CategoryRule>>(Rules);
        public Task UpsertAsync(CategoryRule rule, CancellationToken ct = default) => Task.CompletedTask;
        public Task DeleteAsync(string ruleId, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task ResolveAsync_EnforcesRegexFilenameOverRegexDomainOverExtensionOverDefault()
    {
        var repo = new StubRuleRepo();
        repo.Rules.AddRange(
        [
            new CategoryRule { Id = "ext", CategoryName = "CustomZip", TargetDirectory = @"D:\DL\CustomZip", Priority = 1, RuleType = CategoryRuleType.Extension, Pattern = ".zip", IsEnabled = true },
            new CategoryRule { Id = "dom", CategoryName = "GitHubReleases", TargetDirectory = @"D:\DL\GitHub", Priority = 50, RuleType = CategoryRuleType.RegexDomain, Pattern = @"github\.com", IsEnabled = true },
            new CategoryRule { Id = "fn", CategoryName = "Firmware", TargetDirectory = @"D:\DL\Firmware", Priority = 100, RuleType = CategoryRuleType.RegexFilename, Pattern = @"^router-fw-.*", IsEnabled = true },
            new CategoryRule { Id = "bad", CategoryName = "Broken", TargetDirectory = @"D:\DL\Broken", Priority = 1, RuleType = CategoryRuleType.RegexFilename, Pattern = @"[unclosed(", IsEnabled = true }
        ]);

        var service = new CategorizationService(repo);
        const string root = @"D:\DL";

        // 1. RegexFilename wins even though file is .zip and host is github.com
        var r1 = await service.ResolveAsync("router-fw-v2.zip", new Uri("https://github.com/org/repo/router-fw-v2.zip"), root);
        Assert.Equal("Firmware", r1.CategoryName);
        Assert.Equal("fn", r1.MatchedRuleId);

        // 2. RegexDomain wins over Extension
        var r2 = await service.ResolveAsync("release.zip", new Uri("https://github.com/org/repo/release.zip"), root);
        Assert.Equal("GitHubReleases", r2.CategoryName);
        Assert.Equal("dom", r2.MatchedRuleId);

        // 3. Custom Extension wins over Built-in Archives
        var r3 = await service.ResolveAsync("archive.zip", new Uri("https://cdn.example.com/archive.zip"), root);
        Assert.Equal("CustomZip", r3.CategoryName);
        Assert.Equal("ext", r3.MatchedRuleId);

        // 4. Built-in extension fallback
        var r4 = await service.ResolveAsync("movie.mkv", new Uri("https://cdn.example.com/movie.mkv"), root);
        Assert.Equal("Video", r4.CategoryName);
        Assert.Equal(Path.Combine(Path.GetFullPath(root), "Video"), r4.TargetDirectory);
        Assert.Null(r4.MatchedRuleId);
    }
}
