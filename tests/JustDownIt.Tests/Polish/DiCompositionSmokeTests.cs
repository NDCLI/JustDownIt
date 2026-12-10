using System;
using System.IO;
using System.Threading.Tasks;
using JustDownIt.Core;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Data;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using JustDownIt.WebApi;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace JustDownIt.Tests.Polish;

public sealed class DiCompositionSmokeTests : IAsyncLifetime
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public DiCompositionSmokeTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "JustDownIt_DiSmoke_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "justdownit.db");
    }

    public Task InitializeAsync() => Task.CompletedTask;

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
    public async Task ProductionServiceProvider_ResolvesAllCoreDataWebApiAndDesktopViewModels()
    {
        var settings = new PortableSettings { DefaultDownloadDirectory = _tempDir };
        var settingsStore = new PortableSettingsStore(Path.Combine(_tempDir, "config.json"));

        var services = new ServiceCollection();
        services.AddLogging(builder => builder.ClearProviders());
        services.AddSingleton(settingsStore);
        services.AddJustDownItCore(settings);
        services.AddJustDownItData(_dbPath);
        services.AddJustDownItWebApi();

        services.AddSingleton<ILocalizationService>(_ => LocalizationManager.Instance);
        services.AddSingleton<IClipboardMonitorService, ClipboardMonitorService>();
        services.AddSingleton<INamedPipeIpcServer, NamedPipeIpcServer>();
        services.AddSingleton<INativeMessagingInstaller, NativeMessagingInstaller>();
        services.AddSingleton<IDiagnosticsService, DiagnosticsService>();
        services.AddSingleton<ThemeManagerService>();
        services.AddSingleton<INotificationService, ToastNotificationService>();
        services.AddSingleton<IStartupRegistryService, StartupRegistryService>();
        services.AddSingleton<ITrayIconService, TrayIconService>();
        services.AddSingleton<IWindowNavigator, WindowNavigator>();

        services.AddSingleton<MiniWidgetViewModel>();
        services.AddSingleton<MainViewModel>();
        services.AddTransient<AddDownloadViewModel>();
        services.AddTransient<MediaDownloadViewModel>();
        services.AddTransient<TorrentSelectionViewModel>();
        services.AddTransient<BatchDownloadViewModel>();
        services.AddTransient<QueueManagerViewModel>();
        services.AddTransient<CategoryRulesViewModel>();
        services.AddTransient<PowerCountdownViewModel>();
        services.AddTransient<SettingsViewModel>();
        services.AddTransient<DonateViewModel>();
        services.AddTransient<TaskDetailsViewModel>();
        services.AddTransient<DropZoneViewModel>();

        await using var provider = services.BuildServiceProvider(validateScopes: true);

        await provider.GetRequiredService<DatabaseMigrator>().MigrateAsync();
        var engine = provider.GetRequiredService<IDownloadEngine>();
        await engine.InitializeAsync();

        Assert.NotNull(provider.GetRequiredService<ILocalizationService>());
        Assert.NotNull(provider.GetRequiredService<ITrayIconService>());
        Assert.NotNull(provider.GetRequiredService<IPostProcessor>());
        Assert.NotNull(provider.GetRequiredService<ICategorizationService>());
        Assert.NotNull(provider.GetRequiredService<IBatchUrlExpander>());
        Assert.NotNull(provider.GetRequiredService<IQueueManager>());
        Assert.NotNull(provider.GetRequiredService<ISchedulerService>());
        Assert.NotNull(provider.GetRequiredService<IMediaEngine>());
        Assert.NotNull(provider.GetRequiredService<ITorrentEngine>());
        Assert.NotNull(provider.GetRequiredService<IRemoteWebHostService>());
        Assert.NotNull(provider.GetRequiredService<INamedPipeIpcServer>());
        Assert.NotNull(provider.GetRequiredService<INativeMessagingInstaller>());
        Assert.NotNull(provider.GetRequiredService<MainViewModel>());
        Assert.NotNull(provider.GetRequiredService<MiniWidgetViewModel>());
        Assert.NotNull(provider.GetRequiredService<AddDownloadViewModel>());
        Assert.NotNull(provider.GetRequiredService<MediaDownloadViewModel>());
        Assert.NotNull(provider.GetRequiredService<TorrentSelectionViewModel>());
        Assert.NotNull(provider.GetRequiredService<BatchDownloadViewModel>());
        Assert.NotNull(provider.GetRequiredService<QueueManagerViewModel>());
        Assert.NotNull(provider.GetRequiredService<CategoryRulesViewModel>());
        Assert.NotNull(provider.GetRequiredService<PowerCountdownViewModel>());
        Assert.NotNull(provider.GetRequiredService<SettingsViewModel>());
        Assert.NotNull(provider.GetRequiredService<DonateViewModel>());
        Assert.NotNull(provider.GetRequiredService<TaskDetailsViewModel>());
        Assert.NotNull(provider.GetRequiredService<DropZoneViewModel>());

        await provider.GetRequiredService<ITorrentEngine>().DisposeAsync();
        await provider.GetRequiredService<ISchedulerService>().DisposeAsync();
        await provider.GetRequiredService<INamedPipeIpcServer>().DisposeAsync();
        await provider.GetRequiredService<IRemoteWebHostService>().DisposeAsync();
        await engine.DisposeAsync();
    }
}
