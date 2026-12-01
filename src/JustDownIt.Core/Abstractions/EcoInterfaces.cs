using JustDownIt.Core.Models;

namespace JustDownIt.Core.Abstractions;

public interface ISystemPowerStatusProvider : IDisposable
{
    event EventHandler? PowerModeChanged;
    SystemPowerSnapshot GetPowerStatus();
}

public interface IEcoQoSController
{
    bool IsSupported { get; }
    bool IsEcoModeEnabled { get; }
    bool SetEcoMode(bool enable);
}

public interface IEcoPowerService : IDisposable
{
    PowerProfile CurrentProfile { get; }
    EcoPolicy CurrentPolicy { get; }
    bool IsBackgroundMode { get; }
    int ActiveDownloadCount { get; }
    event EventHandler<EcoPolicy>? PolicyChanged;
    EcoPolicy GetEffectivePolicy(int requestedConnections);
    void SetActiveDownloadCount(int activeCount);
    void SetBackgroundMode(bool isBackground);
    void RefreshPowerStatus();
    DownloadPerformanceMode ResolveEffectiveMode(long fileTotalBytes = -1, int queuedCount = 0) => DownloadPerformanceMode.Balance;
}

public interface IClipboardMonitorService : IDisposable
{
    bool IsMonitoring { get; }
    event EventHandler<ClipboardUrlDetectedEventArgs>? UrlsDetected;
    void Start();
    void Stop();
}
