using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using JustDownIt.Core;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Data;
using JustDownIt.Desktop.Localization;
using JustDownIt.Desktop.Services;
using JustDownIt.Desktop.ViewModels;
using JustDownIt.Desktop.Views;
using JustDownIt.WebApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Serilog;
using Wpf.Ui.Tray.Controls;

namespace JustDownIt.Desktop;

public partial class App : Application, IDisposable
{
    private ServiceProvider? _serviceProvider;
    private NotifyIcon? _trayIcon;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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
        services.AddTransient<DropZoneViewModel>();

        // Views
        services.AddSingleton<MainWindow>();
        services.AddSingleton<TaskbarMiniWidgetWindow>();
        services.AddSingleton<DropZoneWindow>();

        _serviceProvider = services.BuildServiceProvider();

        var migrator = _serviceProvider.GetRequiredService<DatabaseMigrator>();
        await migrator.MigrateAsync();

        var engine = _serviceProvider.GetRequiredService<IDownloadEngine>();
        await engine.InitializeAsync();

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

        queueManager.QueueCompleted += (_, args) =>
        {
            Dispatcher.InvokeAsync(() => navigator.ShowPowerCountdownDialog(args.Action));
        };
        scheduler.Start();
        ipcServer.Start();

        if (settings.RemoteWebApiEnabled && !string.IsNullOrWhiteSpace(settings.RemoteWebApiKey))
        {
            var webHost = _serviceProvider.GetRequiredService<IRemoteWebHostService>();
            await webHost.StartAsync(settings.RemoteWebApiBindAddress, settings.RemoteWebApiPort, settings.RemoteWebApiKey);
        }

        if (settings.EnableClipboardMonitor)
        {
            clipboard.Start();
        }

        SetupSystemTray(navigator, mainVm, localization);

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
    }

    private void SetupSystemTray(IWindowNavigator navigator, MainViewModel mainVm, ILocalizationService localization)
    {
        var menu = new ContextMenu();

        var openItem = new System.Windows.Controls.MenuItem { Header = localization.Get("Tray_Open") };
        openItem.Click += (_, _) => navigator.ShowMainWindow();

        var addItem = new System.Windows.Controls.MenuItem { Header = localization.Get("Tray_AddDownload") };
        addItem.Click += (_, _) => navigator.ShowAddDownloadDialog();

        var pauseAllItem = new System.Windows.Controls.MenuItem { Header = localization.Get("Tray_PauseAll") };
        pauseAllItem.Click += (_, _) => mainVm.StopAllCommand.Execute(null);

        var widgetItem = new System.Windows.Controls.MenuItem { Header = localization.Get("Tray_ToggleWidget") };
        widgetItem.Click += (_, _) => mainVm.ToggleMiniWidgetCommand.Execute(null);

        var dropZoneItem = new System.Windows.Controls.MenuItem { Header = localization.Get("Tray_ToggleDropZone") };
        dropZoneItem.Click += (_, _) => mainVm.ToggleDropZoneCommand.Execute(null);

        var exitItem = new System.Windows.Controls.MenuItem { Header = localization.Get("Tray_Exit") };
        exitItem.Click += (_, _) => ShutdownApplication();

        localization.LanguageChanged += (_, _) =>
        {
            Dispatcher.InvokeAsync(() =>
            {
                openItem.Header = localization.Get("Tray_Open");
                addItem.Header = localization.Get("Tray_AddDownload");
                pauseAllItem.Header = localization.Get("Tray_PauseAll");
                widgetItem.Header = localization.Get("Tray_ToggleWidget");
                dropZoneItem.Header = localization.Get("Tray_ToggleDropZone");
                exitItem.Header = localization.Get("Tray_Exit");
            });
        };

        menu.Items.Add(openItem);
        menu.Items.Add(addItem);
        menu.Items.Add(pauseAllItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(widgetItem);
        menu.Items.Add(dropZoneItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(exitItem);

        System.Windows.Media.ImageSource? trayIconSource = null;
        try
        {
            trayIconSource = System.Windows.Media.Imaging.BitmapFrame.Create(
                new Uri("pack://application:,,,/Resources/AppIcon.ico", UriKind.Absolute));
        }
        catch
        {
            // Fallback cleanly if pack resource cannot be decoded.
        }

        _trayIcon = new NotifyIcon
        {
            TooltipText = "JustDownIt",
            MenuOnRightClick = true,
            FocusOnLeftClick = true,
            Menu = menu
        };

        if (trayIconSource is not null)
        {
            _trayIcon.Icon = trayIconSource;
        }

#pragma warning disable CS8622
        _trayIcon.LeftDoubleClick += (s, args) => navigator.ShowMainWindow();
#pragma warning restore CS8622
        _trayIcon.Register();
    }

    public void Dispose()
    {
        _trayIcon?.Dispose();
        _trayIcon = null;
        _serviceProvider?.Dispose();
        _serviceProvider = null;
        GC.SuppressFinalize(this);
    }

    private void ShutdownApplication()
    {
        if (MainWindow is MainWindow main)
        {
            main.ForceCloseForShutdown();
        }

        Shutdown();
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_trayIcon is not null)
        {
            _trayIcon.Unregister();
            _trayIcon.Dispose();
            _trayIcon = null;
        }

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
