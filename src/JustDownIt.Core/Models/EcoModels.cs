namespace JustDownIt.Core.Models;

public enum PowerProfile
{
    AcPower = 0,
    Battery = 1,
    BatterySaver = 2
}

public sealed record SystemPowerSnapshot(
    bool IsOnAcPower,
    bool IsBatterySaverActive,
    byte BatteryLifePercent,
    bool HasBattery);

public sealed record EcoPolicy(
    PowerProfile Profile,
    int MaxConnectionsPerFile,
    int FlushBufferSizeBytes,
    int UiRefreshIntervalMs,
    bool AnimationsEnabled,
    bool PreferEcoQoS);

public sealed class ClipboardUrlDetectedEventArgs : EventArgs
{
    public ClipboardUrlDetectedEventArgs(string rawText, IReadOnlyList<string> urls, DateTimeOffset detectedAt)
    {
        RawText = rawText ?? throw new ArgumentNullException(nameof(rawText));
        Urls = urls ?? throw new ArgumentNullException(nameof(urls));
        DetectedAt = detectedAt;
    }

    public string RawText { get; }
    public IReadOnlyList<string> Urls { get; }
    public DateTimeOffset DetectedAt { get; }
}
