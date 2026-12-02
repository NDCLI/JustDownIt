using System.Globalization;
using System.Windows;
using JustDownIt.Core;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Core.Updates;
using JustDownIt.Data;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using JustDownIt.Desktop.Views;
using JustDownIt.WebApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;

namespace JustDownIt.Desktop;

public partial class App : Application, IDisposable
{
    private SingleInstanceGuard? _singleInstanceGuard;
    private ServiceProvider? _serviceProvider;
    private ITrayIconService? _trayIconService;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            Log.Error(args.Exception, "Unhandled UI dispatcher exception caught.");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Log.Error(args.Exception, "Unobserved background task exception caught.");
            args.SetObserved();
        };

        _singleInstanceGuard = new SingleInstanceGuard();
        if (!_singleInstanceGuard.IsPrimaryInstance)
        {
            _singleInstanceGuard.SignalExistingInstance();
            _singleInstanceGuard.Dispose();
            _singleInstanceGuard = null;
            Shutdown(0);
            return;
        }

        var baseDir = AppPaths.GetBaseDirectory();
        var logsDir = AppPaths.GetLogsDirectory(baseDir);
        System.IO.Directory.CreateDirectory(logsDir);

        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .WriteTo.File(
                System.IO.Path.Combine(logsDir, "justdownit-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 7,
                formatProvider: CultureInfo.InvariantCulture)
            .CreateLogger();

        var settingsStore = new PortableSettingsStore(AppPaths.GetConfigFilePath(baseDir));
        var settings = await settingsStore.LoadAsync();

        var services = new ServiceCollection();
        services.AddLogging(builder =>
        {
            builder.ClearProviders();
            builder.AddSerilog(Log.Logger, dispose: true);
        });

        services.AddSingleton(settingsStore);
        services.AddJustDownItCore(settings);
        services.AddJustDownItData(AppPaths.GetDatabaseFilePath(baseDir));
        services.AddJustDownItWebApi();

        // Desktop services
        services.AddSingleton<ILocalizationService>(_ => LocalizationManager.Instance);
        services.AddSingleton<IClipboardMonitorService, ClipboardMonitorService>();
        services.AddSingleton<INamedPipeIpcServer, NamedPipeIpcServer>();
        services.AddSingleton<INativeMessagingInstaller, NativeMessagingInstaller>();
        services.AddSingleton<ThemeManagerService>();
        services.AddSingleton<INotificationService, ToastNotificationService>();
        services.AddSingleton<IStartupRegistryService, StartupRegistryService>();
        services.AddSingleton<ITrayIconService, TrayIconService>();
        services.AddSingleton<IWindowNavigator, WindowNavigator>();

        // ViewModels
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
        services.AddTransient<TaskDetailsViewModel>();
        services.AddTransient<RefreshAddressViewModel>();
        services.AddTransient<DropZoneViewModel>();
        services.AddTransient<BrowserDownloadPopupViewModel>();

        // Views
        services.AddSingleton<MainWindow>();
        services.AddSingleton<TaskbarMiniWidgetWindow>();
        services.AddSingleton<DropZoneWindow>();

        _serviceProvider = services.BuildServiceProvider();

        var migrator = _serviceProvider.GetRequiredService<DatabaseMigrator>();
        await migrator.MigrateAsync();

        var engine = _serviceProvider.GetRequiredService<IDownloadEngine>();
        await engine.InitializeAsync();

        var torrentEngine = _serviceProvider.GetRequiredService<ITorrentEngine>();
        await torrentEngine.InitializeAsync();

        var localization = _serviceProvider.GetRequiredService<ILocalizationService>();
        localization.SetLanguage(settings.Language);

        var themeManager = _serviceProvider.GetRequiredService<ThemeManagerService>();
        themeManager.ApplyAppearance(settings);

        var mainWindow = _serviceProvider.GetRequiredService<MainWindow>();
        MainWindow = mainWindow;

        var navigator = _serviceProvider.GetRequiredService<IWindowNavigator>();
        var mainVm = _serviceProvider.GetRequiredService<MainViewModel>();
        var ecoPower = _serviceProvider.GetRequiredService<IEcoPowerService>();
        var clipboard = _serviceProvider.GetRequiredService<IClipboardMonitorService>();
        var queueManager = _serviceProvider.GetRequiredService<IQueueManager>();
        var scheduler = _serviceProvider.GetRequiredService<ISchedulerService>();
        var ipcServer = _serviceProvider.GetRequiredService<INamedPipeIpcServer>();
        var trayIcon = _serviceProvider.GetRequiredService<ITrayIconService>();
        _trayIconService = trayIcon;

        queueManager.QueueCompleted += (_, args) =>
        {
            Dispatcher.InvokeAsync(() => navigator.ShowPowerCountdownDialog(args.Action));
        };
        ipcServer.DownloadIntercepted += (_, args) =>
        {
            Dispatcher.InvokeAsync(() => navigator.ShowBrowserDownloadPopup(args));
        };
        if (_singleInstanceGuard is not null)
        {
            _singleInstanceGuard.ActivationRequested += (_, _) =>
            {
                Dispatcher.InvokeAsync(() => navigator.ShowMainWindow());
            };
        }
        scheduler.Start();
        ipcServer.Start();

        // Automatically keep staged browser extension files & Native Messaging manifests synced after app updates.
        _ = Task.Run(() => _serviceProvider.GetService<INativeMessagingInstaller>()?.SyncExtensionAndHostOnStartup());

        if (settings.RemoteWebApiEnabled && !string.IsNullOrWhiteSpace(settings.RemoteWebApiKey))
        {
            var webHost = _serviceProvider.GetRequiredService<IRemoteWebHostService>();
            await webHost.StartAsync(settings.RemoteWebApiBindAddress, settings.RemoteWebApiPort, settings.RemoteWebApiKey);
        }

        if (settings.EnableClipboardMonitor)
        {
            clipboard.Start();
        }

        SetupSystemTray(trayIcon, navigator, mainVm, engine);

        if (settings.EnableMiniWidget)
        {
            navigator.SetMiniWidgetVisible(true);
        }

        if (settings.EnableDropZone)
        {
            navigator.SetDropZoneVisible(true);
        }

        var startMinimized = e.Args.Any(static a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (startMinimized)
        {
            ecoPower.SetBackgroundMode(true);
        }
        else
        {
            mainWindow.Show();
        }

        if (settings.AutoCheckForUpdates)
        {
            var updater = _serviceProvider.GetService<IAppUpdater>();
            var notifications = _serviceProvider.GetService<INotificationService>();
            if (updater is not null && notifications is not null)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                        var info = await updater.CheckForUpdateAsync().ConfigureAwait(false);
                        if (info.IsUpdateAvailable)
                        {
                            notifications.ShowDownloadCompleted(
                                $"JustDownIt v{info.LatestVersion}",
                                info.ReleasePageUrl);
                        }
                    }
                    catch
                    {
                        // Silent background update check.
                    }
                });
            }
        }
    }

    private void SetupSystemTray(
        ITrayIconService trayIcon,
        IWindowNavigator navigator,
        MainViewModel mainVm,
        IDownloadEngine engine)
    {
        trayIcon.OpenRequested += (_, _) => navigator.ShowMainWindow();
        trayIcon.AddDownloadRequested += (_, _) => navigator.ShowAddDownloadDialog();
        trayIcon.PauseAllRequested += (_, _) => mainVm.StopAllCommand.Execute(null);
        trayIcon.ToggleMiniWidgetRequested += (_, _) => mainVm.ToggleMiniWidgetCommand.Execute(null);
        trayIcon.ToggleDropZoneRequested += (_, _) => mainVm.ToggleDropZoneCommand.Execute(null);
        trayIcon.ExitRequested += (_, _) => ShutdownApplication();
        trayIcon.Initialize();

        engine.SnapshotUpdated += (_, snap) =>
        {
            var tooltip = snap.ActiveDownloadCount > 0
                ? $"JustDownIt — {snap.ActiveDownloadCount} · {DownloadRowViewModel.FormatSpeed(snap.AggregateSpeedBytesPerSecond)}"
                : "JustDownIt";
            _ = Dispatcher.InvokeAsync(() => trayIcon.UpdateTooltip(tooltip));
        };
    }

    public void Dispose()
    {
        _singleInstanceGuard?.Dispose();
        _singleInstanceGuard = null;
        _trayIconService?.Dispose();
        _trayIconService = null;
        _serviceProvider?.Dispose();
        _serviceProvider = null;
        GC.SuppressFinalize(this);
    }

    public void ShutdownApplication()
    {
        _trayIconService?.Dispose();
        _trayIconService = null;

        _serviceProvider?.GetService<IWindowNavigator>()?.CloseAuxiliaryWindows();

        if (MainWindow is MainWindow main)
        {
            main.ForceCloseForShutdown();
        }

        Shutdown(0);
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _singleInstanceGuard?.Dispose();
        _singleInstanceGuard = null;
        _trayIconService?.Dispose();
        _trayIconService = null;

        if (_serviceProvider is not null)
        {
            if (_serviceProvider.GetService<IRemoteWebHostService>() is { } webHost)
            {
                await webHost.DisposeAsync();
            }

            if (_serviceProvider.GetService<ITorrentEngine>() is { } torrentEngine)
            {
                await torrentEngine.DisposeAsync();
            }

            if (_serviceProvider.GetService<INamedPipeIpcServer>() is { } ipc)
            {
                await ipc.DisposeAsync();
            }

            if (_serviceProvider.GetService<ISchedulerService>() is { } scheduler)
            {
                await scheduler.DisposeAsync();
            }

            if (_serviceProvider.GetService<IClipboardMonitorService>() is { } clipboard)
            {
                clipboard.Dispose();
            }

            if (_serviceProvider.GetService<IDownloadEngine>() is { } engine)
            {
                await engine.DisposeAsync();
            }

            await _serviceProvider.DisposeAsync();
            _serviceProvider = null;
        }

        await Log.CloseAndFlushAsync();
        base.OnExit(e);
    }
}
