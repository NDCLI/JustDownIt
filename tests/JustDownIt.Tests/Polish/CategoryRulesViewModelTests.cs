using System;
using System.IO;
using System.Threading.Tasks;
using JustDownIt.Core.Models;
using JustDownIt.Data;
using JustDownIt.Data.Repositories;
using JustDownIt.Desktop.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class CategoryRulesViewModelTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private CategoryRuleRepository _repo = null!;

    public CategoryRulesViewModelTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_CatRulesVm_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "justdownit.db");
    }

    public async Task InitializeAsync()
    {
        var factory = new SqliteConnectionFactory(_dbPath);
        await new DatabaseMigrator(factory).MigrateAsync();
        _repo = new CategoryRuleRepository(factory);
    }

    public Task DisposeAsync()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }

        return Task.CompletedTask;
    }

    [Fact]
    public async Task CategoryRulesViewModel_ValidatesRegexAndPersistsCrudChanges()
    {
        var settings = new PortableSettings { DefaultDownloadDirectory = _tempDir };
        var vm = new CategoryRulesViewModel(_repo, settings);
        await vm.LoadAsync();
        Assert.Empty(vm.Rules);

        vm.NewRuleCommand.Execute(null);
        vm.EditCategoryName = "Distros";
        vm.EditRuleType = CategoryRuleType.RegexFilename;
        vm.EditPattern = "[unclosed";
        await vm.SaveRuleCommand.ExecuteAsync(null);

        Assert.Contains("Invalid regex", vm.StatusMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(vm.Rules);

        vm.EditPattern = @"^ubuntu.*\.iso$";
        vm.EditTargetDirectory = Path.Combine(_tempDir, "Distros");
        vm.EditPriority = 10;
        await vm.SaveRuleCommand.ExecuteAsync(null);

        Assert.Single(vm.Rules);
        Assert.Equal("Distros", vm.Rules[0].CategoryName);
        Assert.Equal(@"^ubuntu.*\.iso$", vm.Rules[0].Pattern);

        vm.EditPriority = 5;
        await vm.SaveRuleCommand.ExecuteAsync(null);
        Assert.Single(vm.Rules);
        Assert.Equal(5, vm.Rules[0].Priority);

        vm.SelectedRule = vm.Rules[0];
        await vm.DeleteSelectedCommand.ExecuteAsync(null);
        Assert.Empty(vm.Rules);
        Assert.Empty(await _repo.GetAllAsync());
    }
}
