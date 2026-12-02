using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Engine;
using JustDownIt.Core.Models;
using JustDownIt.Desktop.Controls;
using JustDownIt.Desktop.Services;

namespace JustDownIt.Desktop.ViewModels;

public sealed partial class MiniWidgetViewModel : ObservableObject
{
    private static readonly DownloadPerformanceMode[] ModeCycleOrder =
    [
        DownloadPerformanceMode.Eco,
        DownloadPerformanceMode.Balance,
        DownloadPerformanceMode.Turbo,
        DownloadPerformanceMode.Heavy24x7,
        DownloadPerformanceMode.Auto
    ];

    private readonly IDownloadEngine _engine;
    private readonly IWindowNavigator _navigator;
    private readonly PortableSettings? _settings;
    private readonly IEcoPowerService? _ecoPowerService;
    private readonly PortableSettingsStore? _settingsStore;

    [ObservableProperty]
    private string _aggregateSpeedDisplay = "0 B/s";

    [ObservableProperty]
    private int _activeCount;

    [ObservableProperty]
    private double _aggregateProgressPercent;

    [ObservableProperty]
    private string _powerModeLabel = "AC";

    [ObservableProperty]
    private bool _isFlyoutOpen;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeShortLabel))]
    [NotifyPropertyChangedFor(nameof(ModeBadgeBrush))]
    [NotifyPropertyChangedFor(nameof(ModeTooltip))]
    [NotifyPropertyChangedFor(nameof(IsEcoMode))]
    [NotifyPropertyChangedFor(nameof(IsBalanceMode))]
    [NotifyPropertyChangedFor(nameof(IsTurboMode))]
    [NotifyPropertyChangedFor(nameof(IsHeavy24x7Mode))]
    [NotifyPropertyChangedFor(nameof(IsAutoMode))]
    private DownloadPerformanceMode _currentPerformanceMode = DownloadPerformanceMode.Auto;

    public MiniWidgetViewModel(
        IDownloadEngine engine,
        IWindowNavigator navigator,
        PortableSettings? settings = null,
        IEcoPowerService? ecoPowerService = null,
        PortableSettingsStore? settingsStore = null)
    {
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _navigator = navigator ?? throw new ArgumentNullException(nameof(navigator));
        _settings = settings;
        _ecoPowerService = ecoPowerService;
        _settingsStore = settingsStore;
        if (_settings is not null)
        {
            _currentPerformanceMode = _settings.PerformanceMode;
        }
    }

    public ObservableCollection<DownloadRowViewModel> ActiveTasks { get; } = [];

    public bool IsEcoMode => CurrentPerformanceMode == DownloadPerformanceMode.Eco;
    public bool IsBalanceMode => CurrentPerformanceMode == DownloadPerformanceMode.Balance;
    public bool IsTurboMode => CurrentPerformanceMode == DownloadPerformanceMode.Turbo;
    public bool IsHeavy24x7Mode => CurrentPerformanceMode == DownloadPerformanceMode.Heavy24x7;
    public bool IsAutoMode => CurrentPerformanceMode == DownloadPerformanceMode.Auto;

    public string ModeShortLabel => CurrentPerformanceMode switch
    {
        DownloadPerformanceMode.Eco => "Eco",
        DownloadPerformanceMode.Balance => "Bal",
        DownloadPerformanceMode.Turbo => "Turbo",
        DownloadPerformanceMode.Heavy24x7 => "24/7",
        _ => "Auto"
    };

    public Brush ModeBadgeBrush
    {
        get
        {
            var brush = new SolidColorBrush(ModeSwitcherControl.GetColorForMode(CurrentPerformanceMode));
            brush.Freeze();
            return brush;
        }
    }

    public string ModeTooltip => CurrentPerformanceMode switch
    {
        DownloadPerformanceMode.Eco => "Eco — Bấm để chuyển nhanh chế độ",
        DownloadPerformanceMode.Balance => "Balance — Bấm để chuyển nhanh chế độ",
        DownloadPerformanceMode.Turbo => "Turbo — Bấm để chuyển nhanh chế độ",
        DownloadPerformanceMode.Heavy24x7 => "Heavy 24/7 — Bấm để chuyển nhanh chế độ",
        _ => "Auto — Bấm để chuyển nhanh chế độ"
    };

    public void SyncModeFromSettings()
    {
        if (_settings is not null && CurrentPerformanceMode != _settings.PerformanceMode)
        {
            CurrentPerformanceMode = _settings.PerformanceMode;
        }
    }

    public void UpdateFromSnapshot(EngineSnapshot snapshot, PowerProfile profile)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        SyncModeFromSettings();

        ActiveCount = snapshot.ActiveDownloadCount;
        AggregateSpeedDisplay = snapshot.AggregateSpeedBytesPerSecond > 0
            ? DownloadRowViewModel.FormatSpeed(snapshot.AggregateSpeedBytesPerSecond)
            : "Idle";

        PowerModeLabel = profile switch
        {
            PowerProfile.BatterySaver => "ECO+",
            PowerProfile.Battery => "BAT",
            _ => "AC"
        };

        long totalBytes = 0;
        long downloadedBytes = 0;
        foreach (var item in snapshot.Items)
        {
            if (item.TotalBytes > 0)
            {
                totalBytes += item.TotalBytes;
                downloadedBytes += Math.Min(item.DownloadedBytes, item.TotalBytes);
            }
        }

        AggregateProgressPercent = totalBytes > 0
            ? Math.Clamp((downloadedBytes * 100.0) / totalBytes, 0.0, 100.0)
            : 0.0;

        var activeIds = snapshot.Items.Select(static i => i.DownloadId).ToHashSet(StringComparer.Ordinal);
        for (var i = ActiveTasks.Count - 1; i >= 0; i--)
        {
            if (!activeIds.Contains(ActiveTasks[i].Id))
            {
                ActiveTasks.RemoveAt(i);
            }
        }

        foreach (var snap in snapshot.Items)
        {
            var existing = ActiveTasks.FirstOrDefault(r => string.Equals(r.Id, snap.DownloadId, StringComparison.Ordinal));
            if (existing is null)
            {
                var row = new DownloadRowViewModel(new DownloadItem
                {
                    Id = snap.DownloadId,
                    Filename = snap.Filename,
                    Status = snap.Status,
                    TotalBytes = snap.TotalBytes,
                    DownloadedBytes = snap.DownloadedBytes,
                    ErrorMessage = snap.ErrorMessage
                });
                row.ApplySnapshot(snap);
                ActiveTasks.Add(row);
            }
            else
            {
                existing.ApplySnapshot(snap);
            }
        }
    }

    [RelayCommand]
    private Task CyclePerformanceModeAsync()
    {
        var idx = Array.IndexOf(ModeCycleOrder, CurrentPerformanceMode);
        var next = ModeCycleOrder[(idx + 1) % ModeCycleOrder.Length];
        return SetPerformanceModeAsync(next.ToString());
    }

    [RelayCommand]
    private async Task SetPerformanceModeAsync(string? modeName)
    {
        if (string.IsNullOrWhiteSpace(modeName) ||
            !Enum.TryParse<DownloadPerformanceMode>(modeName, ignoreCase: true, out var mode))
        {
            return;
        }

        CurrentPerformanceMode = mode;
        _settings?.ApplyPerformanceMode(mode);
        _ecoPowerService?.RefreshPowerStatus();

        if (_settings is not null && _settingsStore is not null)
        {
            try
            {
                await _settingsStore.SaveAsync(_settings).ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Keep live mode responsive even if config file is momentarily busy.
            }
        }
    }

    [RelayCommand]
    private void ToggleFlyout()
    {
        IsFlyoutOpen = !IsFlyoutOpen;
    }

    [RelayCommand]
    private async Task PauseOrResumeTaskAsync(DownloadRowViewModel? row)
    {
        if (row is null)
        {
            return;
        }

        if (row.Status is DownloadStatus.Downloading or DownloadStatus.Probing)
        {
            await _engine.PauseAsync(row.Id).ConfigureAwait(false);
        }
        else
        {
            await _engine.ResumeAsync(row.Id).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    private void OpenMainWindow()
    {
        IsFlyoutOpen = false;
        _navigator.ShowMainWindow();
    }

    [RelayCommand]
    private void HideToTray()
    {
        IsFlyoutOpen = false;
        _navigator.SetMiniWidgetVisible(false);
    }

    [RelayCommand]
    private void ExitApplication()
    {
        IsFlyoutOpen = false;
        _navigator.RequestExitApplication();
    }
}
