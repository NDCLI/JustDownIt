using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Models;

namespace JustDownIt.Core.Eco;

/// <summary>
/// Dynamically adjusts concurrency, SSD flush buffer size, UI refresh cadence,
/// animations, and Windows EcoQoS according to AC/DC power state and activity.
/// </summary>
public sealed class EcoPowerService : IEcoPowerService
{
    public const int AcUiRefreshIntervalMs = 300;
    public const int DcUiRefreshIntervalMs = 1000;
    public const int BatteryMaxConnections = 8;
    public const int BatterySaverMaxConnections = 6;

    private readonly ISystemPowerStatusProvider _powerStatusProvider;
    private readonly IEcoQoSController _ecoQoSController;
    private readonly ISystemAwakeService? _systemAwakeService;
    private readonly PortableSettings _settings;
    private readonly object _sync = new();

    private PowerProfile _currentProfile;
    private EcoPolicy _currentPolicy;
    private bool _isBackgroundMode;
    private int _activeDownloadCount;
    private int _disposed;

    public EcoPowerService(
        ISystemPowerStatusProvider powerStatusProvider,
        IEcoQoSController ecoQoSController,
        PortableSettings? settings = null,
        ISystemAwakeService? systemAwakeService = null)
    {
        _powerStatusProvider = powerStatusProvider ?? throw new ArgumentNullException(nameof(powerStatusProvider));
        _ecoQoSController = ecoQoSController ?? throw new ArgumentNullException(nameof(ecoQoSController));
        _settings = settings ?? new PortableSettings();
        _systemAwakeService = systemAwakeService;

        _powerStatusProvider.PowerModeChanged += OnPowerModeChanged;

        var snapshot = _powerStatusProvider.GetPowerStatus();
        _currentProfile = ResolveProfile(snapshot);
        _currentPolicy = BuildPolicy(_currentProfile, _settings.DefaultMaxConnections, preferEcoQoS: true);
        _ecoQoSController.SetEcoMode(true);
    }

    public event EventHandler<EcoPolicy>? PolicyChanged;

    public PowerProfile CurrentProfile
    {
        get
        {
            lock (_sync)
            {
                return _currentProfile;
            }
        }
    }

    public EcoPolicy CurrentPolicy
    {
        get
        {
            lock (_sync)
            {
                return _currentPolicy;
            }
        }
    }

    public bool IsBackgroundMode
    {
        get
        {
            lock (_sync)
            {
                return _isBackgroundMode;
            }
        }
    }

    public int ActiveDownloadCount
    {
        get
        {
            lock (_sync)
            {
                return _activeDownloadCount;
            }
        }
    }

    public EcoPolicy GetEffectivePolicy(int requestedConnections)
    {
        lock (_sync)
        {
            var clampedRequested = Math.Clamp(requestedConnections, 1, 48);
            return BuildPolicy(_currentProfile, clampedRequested, ShouldEnableEcoQoS_NoLock());
        }
    }

    public void SetActiveDownloadCount(int activeCount)
    {
        EcoPolicy? updated = null;
        lock (_sync)
        {
            _activeDownloadCount = Math.Max(0, activeCount);
            updated = RecalculateState_NoLock();
        }

        if (updated is not null)
        {
            PolicyChanged?.Invoke(this, updated);
        }
    }

    public void SetBackgroundMode(bool isBackground)
    {
        EcoPolicy? updated = null;
        lock (_sync)
        {
            if (_isBackgroundMode == isBackground)
            {
                return;
            }

            _isBackgroundMode = isBackground;
            updated = RecalculateState_NoLock();
        }

        if (updated is not null)
        {
            PolicyChanged?.Invoke(this, updated);
        }
    }

    public void RefreshPowerStatus()
    {
        var snapshot = _powerStatusProvider.GetPowerStatus();
        var nextProfile = ResolveProfile(snapshot);

        EcoPolicy? updated = null;
        lock (_sync)
        {
            _currentProfile = nextProfile;
            updated = RecalculateState_NoLock();
        }

        if (updated is not null)
        {
            PolicyChanged?.Invoke(this, updated);
        }
    }

    private void OnPowerModeChanged(object? sender, EventArgs e)
    {
        if (Volatile.Read(ref _disposed) == 0)
        {
            RefreshPowerStatus();
        }
    }

    private EcoPolicy? RecalculateState_NoLock()
    {
        var preferEco = ShouldEnableEcoQoS_NoLock();
        _ecoQoSController.SetEcoMode(preferEco);
        _systemAwakeService?.SetKeepingAwake(
            _activeDownloadCount > 0 &&
            (_settings.PreventSleepWhileDownloading || _settings.PerformanceMode == DownloadPerformanceMode.Marathon));

        var nextPolicy = BuildPolicy(_currentProfile, Math.Clamp(_settings.DefaultMaxConnections, 1, 48), preferEco);
        if (nextPolicy == _currentPolicy)
        {
            return null;
        }

        _currentPolicy = nextPolicy;
        return nextPolicy;
    }

    private bool ShouldEnableEcoQoS_NoLock() =>
        _settings.PerformanceMode == DownloadPerformanceMode.Marathon ||
        _settings.LowImpactPerformanceMode ||
        _activeDownloadCount == 0 ||
        _isBackgroundMode ||
        _currentProfile != PowerProfile.AcPower;

    private EcoPolicy BuildPolicy(PowerProfile profile, int requestedConnections, bool preferEcoQoS)
    {
        return profile switch
        {
            PowerProfile.BatterySaver => new EcoPolicy(
                Profile: PowerProfile.BatterySaver,
                MaxConnectionsPerFile: Math.Clamp(requestedConnections, 1, BatterySaverMaxConnections),
                FlushBufferSizeBytes: Math.Clamp(_settings.BufferFlushSizeDcBytes, 65_536, 4_194_304),
                UiRefreshIntervalMs: DcUiRefreshIntervalMs,
                AnimationsEnabled: false,
                PreferEcoQoS: preferEcoQoS),

            PowerProfile.Battery => new EcoPolicy(
                Profile: PowerProfile.Battery,
                MaxConnectionsPerFile: Math.Clamp(requestedConnections, 1, BatteryMaxConnections),
                FlushBufferSizeBytes: Math.Clamp(_settings.BufferFlushSizeDcBytes, 65_536, 4_194_304),
                UiRefreshIntervalMs: DcUiRefreshIntervalMs,
                AnimationsEnabled: false,
                PreferEcoQoS: preferEcoQoS),

            _ when _settings.PerformanceMode == DownloadPerformanceMode.Marathon => new EcoPolicy(
                Profile: PowerProfile.AcPower,
                MaxConnectionsPerFile: Math.Clamp(requestedConnections, 1, 16),
                FlushBufferSizeBytes: 4_194_304,
                UiRefreshIntervalMs: 750,
                AnimationsEnabled: true,
                PreferEcoQoS: true),

            _ when _settings.LowImpactPerformanceMode => new EcoPolicy(
                Profile: PowerProfile.AcPower,
                MaxConnectionsPerFile: Math.Clamp(requestedConnections, 1, 8),
                FlushBufferSizeBytes: Math.Clamp(Math.Max(_settings.BufferFlushSizeAcBytes, 2_097_152), 65_536, 4_194_304),
                UiRefreshIntervalMs: 600,
                AnimationsEnabled: true,
                PreferEcoQoS: true),

            _ when _settings.PerformanceMode == DownloadPerformanceMode.Balanced => new EcoPolicy(
                Profile: PowerProfile.AcPower,
                MaxConnectionsPerFile: Math.Clamp(requestedConnections, 1, 24),
                FlushBufferSizeBytes: Math.Clamp(_settings.BufferFlushSizeAcBytes, 65_536, 4_194_304),
                UiRefreshIntervalMs: AcUiRefreshIntervalMs,
                AnimationsEnabled: true,
                PreferEcoQoS: preferEcoQoS),

            _ => new EcoPolicy(
                Profile: PowerProfile.AcPower,
                MaxConnectionsPerFile: Math.Clamp(requestedConnections, 1, 48),
                FlushBufferSizeBytes: Math.Clamp(_settings.BufferFlushSizeAcBytes, 65_536, 4_194_304),
                UiRefreshIntervalMs: AcUiRefreshIntervalMs,
                AnimationsEnabled: true,
                PreferEcoQoS: preferEcoQoS)
        };
    }

    private static PowerProfile ResolveProfile(SystemPowerSnapshot snapshot)
    {
        if (snapshot.IsBatterySaverActive)
        {
            return PowerProfile.BatterySaver;
        }

        return snapshot.IsOnAcPower ? PowerProfile.AcPower : PowerProfile.Battery;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _powerStatusProvider.PowerModeChanged -= OnPowerModeChanged;
            _systemAwakeService?.SetKeepingAwake(false);
        }
    }
}
