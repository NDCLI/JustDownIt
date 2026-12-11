using CommunityToolkit.WinUI.Notifications;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Views;
using Microsoft.Extensions.Logging;
using System.Windows;

namespace JustDownIt.Desktop.Services;

public interface INotificationService
{
    void ShowDownloadCompleted(string filename, string finalPath);
    void ShowDownloadFailed(string filename, string errorMessage);
    void ShowUpdateAvailable(string version, string releaseUrl) { }
}

public sealed class ToastNotificationService : INotificationService
{
    private readonly PortableSettings _settings;
    private readonly ILogger<ToastNotificationService> _logger;
    private readonly Action<string, string>? _fallbackNotifier;
    private readonly IWindowNavigator? _navigator;

    public ToastNotificationService(
        PortableSettings settings,
        ILogger<ToastNotificationService> logger,
        Action<string, string>? fallbackNotifier = null,
        IWindowNavigator? navigator = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _fallbackNotifier = fallbackNotifier;
        _navigator = navigator;
    }

    public void ShowDownloadCompleted(string filename, string finalPath)
    {
        if (!_settings.EnableToastNotifications)
        {
            return;
        }

        if (Application.Current is not { } app || _navigator is not { } navigator)
        {
            TryShowToast("Download Complete", $"{filename} saved to {finalPath}");
            return;
        }

        _ = app.Dispatcher.InvokeAsync(() =>
        {
            if (!app.Dispatcher.HasShutdownStarted)
            {
                new DownloadCompletedWindow(filename, finalPath, navigator).Show();
            }
        });
    }

    public void ShowDownloadFailed(string filename, string errorMessage)
    {
        if (!_settings.EnableToastNotifications)
        {
            return;
        }

        TryShowToast("Download Failed", $"{filename}: {errorMessage}");
    }

    public void ShowUpdateAvailable(string version, string releaseUrl)
    {
        if (!_settings.EnableToastNotifications)
        {
            return;
        }

        TryShowToast("JustDownIt Update Available", $"Version v{version} is ready in Settings → Updates ({releaseUrl}).");
    }

    private void TryShowToast(string title, string body)
    {
        try
        {
            new ToastContentBuilder()
                .AddText(title)
                .AddText(body)
                .Show();
        }
        catch (Exception ex)
        {
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "WinRT Toast failed; invoking fallback notifier.");
            }

            _fallbackNotifier?.Invoke(title, body);
        }
    }
}
