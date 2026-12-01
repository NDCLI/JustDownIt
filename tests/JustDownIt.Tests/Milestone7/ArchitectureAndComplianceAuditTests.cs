using System;
using System.IO;
using System.Linq;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Interop;
using JustDownIt.WebApi;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone7;

public sealed class ArchitectureAndComplianceAuditTests
{
    [Fact]
    public void CoreAssembly_HasZeroUiSqliteOrAspNetDependencies()
    {
        var referenced = typeof(DownloadEngine).Assembly
            .GetReferencedAssemblies()
            .Select(static a => a.Name ?? string.Empty)
            .ToList();

        Assert.DoesNotContain(referenced, static n => n.Contains("PresentationFramework", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, static n => n.Contains("PresentationCore", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, static n => n.Contains("WindowsBase", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, static n => n.Contains("Microsoft.Data.Sqlite", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(referenced, static n => n.Contains("Microsoft.AspNetCore", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DesktopCodeBehindFiles_ContainZeroDataOrNetworkBusinessLogic()
    {
        var repoRoot = FindRepoRoot();
        var desktopDir = Path.Combine(repoRoot, "src", "JustDownIt.Desktop");
        var codeBehindFiles = Directory.GetFiles(desktopDir, "*.xaml.cs", SearchOption.AllDirectories)
            .Where(static p => !p.EndsWith("App.xaml.cs", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(codeBehindFiles);

        foreach (var file in codeBehindFiles)
        {
            var content = File.ReadAllText(file);
            Assert.DoesNotContain("SqliteConnection", content, StringComparison.Ordinal);
            Assert.DoesNotContain("JustDownIt.Data", content, StringComparison.Ordinal);
            Assert.DoesNotContain("HttpClient", content, StringComparison.Ordinal);
            Assert.DoesNotContain("DownloadEngine", content, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PortableDefaultsAndWin10CompatibilityGuards_HoldCleanly()
    {
        var settings = new PortableSettings();
        Assert.False(settings.RemoteWebApiEnabled);
        Assert.False(settings.StartWithWindows);
        Assert.False(new RemoteWebHostOptions().Enabled);

        var eco = new Win32EcoQoSController(NullLogger<Win32EcoQoSController>.Instance);
        _ = eco.SetEcoMode(true);
        _ = eco.SetEcoMode(false);

        var info = TaskbarInterop.GetTaskbarInfo();
        Assert.True(info.DpiScaleX > 0 && info.DpiScaleY > 0);
        Win32WindowHelper.ApplyToolWindowNoActivate(nint.Zero);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "JustDownIt.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate JustDownIt.sln repository root.");
    }
}
