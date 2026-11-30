using System;
using System.Collections.Generic;
using JustDownIt.Core.Abstractions;
using JustDownIt.Core.Eco;
using JustDownIt.Core.Models;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JustDownIt.Tests.Milestone2;

public sealed class EcoPowerServiceTests
{
    private sealed class FakePowerStatusProvider : ISystemPowerStatusProvider
    {
        public SystemPowerSnapshot Snapshot { get; set; } = new(true, false, 100, true);
        public event EventHandler? PowerModeChanged;

        public SystemPowerSnapshot GetPowerStatus() => Snapshot;

        public void RaisePowerModeChanged(SystemPowerSnapshot next)
        {
            Snapshot = next;
            PowerModeChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeEcoQoSController : IEcoQoSController
    {
        public bool IsSupported => true;
        public bool IsEcoModeEnabled { get; private set; }
        public List<bool> Transitions { get; } = [];

        public bool SetEcoMode(bool enable)
        {
            IsEcoModeEnabled = enable;
            Transitions.Add(enable);
            return true;
        }
    }

    [Fact]
    public void Policy_AdaptsConcurrencyFlushBufferUiRateAndEcoQoSAcrossAcBatteryAndBatterySaver()
    {
        var provider = new FakePowerStatusProvider();
        var ecoQos = new FakeEcoQoSController();
        var settings = new PortableSettings
        {
            DefaultMaxConnections = 16,
            BufferFlushSizeAcBytes = 1_048_576,
            BufferFlushSizeDcBytes = 4_194_304
        };

        using var service = new EcoPowerService(provider, ecoQos, settings);

        // Idle at startup => EcoQoS ON, AC policy
        Assert.Equal(PowerProfile.AcPower, service.CurrentProfile);
        Assert.True(ecoQos.IsEcoModeEnabled);
        Assert.Equal(16, service.CurrentPolicy.MaxConnectionsPerFile);
        Assert.Equal(1_048_576, service.CurrentPolicy.FlushBufferSizeBytes);
        Assert.Equal(300, service.CurrentPolicy.UiRefreshIntervalMs);
        Assert.True(service.CurrentPolicy.AnimationsEnabled);

        // Active foreground download on AC => EcoQoS OFF for maximum throughput
        service.SetActiveDownloadCount(1);
        Assert.False(ecoQos.IsEcoModeEnabled);

        // Switch to DC Battery while active => EcoQoS ON, cap <= 8, 4 MB buffer, 1000 ms UI
        EcoPolicy? observedChange = null;
        service.PolicyChanged += (_, p) => observedChange = p;
        provider.RaisePowerModeChanged(new SystemPowerSnapshot(false, false, 70, true));

        Assert.Equal(PowerProfile.Battery, service.CurrentProfile);
        Assert.True(ecoQos.IsEcoModeEnabled);
        Assert.NotNull(observedChange);
        Assert.Equal(8, service.CurrentPolicy.MaxConnectionsPerFile);
        Assert.Equal(4_194_304, service.CurrentPolicy.FlushBufferSizeBytes);
        Assert.Equal(1000, service.CurrentPolicy.UiRefreshIntervalMs);
        Assert.False(service.CurrentPolicy.AnimationsEnabled);

        // Switch to Battery Saver => cap <= 6
        provider.RaisePowerModeChanged(new SystemPowerSnapshot(false, true, 18, true));
        Assert.Equal(PowerProfile.BatterySaver, service.CurrentProfile);
        Assert.Equal(6, service.GetEffectivePolicy(32).MaxConnectionsPerFile);
        Assert.True(ecoQos.IsEcoModeEnabled);

        // Back to AC while still active, then minimize to tray (background mode) => EcoQoS ON again
        provider.RaisePowerModeChanged(new SystemPowerSnapshot(true, false, 25, true));
        Assert.False(ecoQos.IsEcoModeEnabled);
        service.SetBackgroundMode(true);
        Assert.True(ecoQos.IsEcoModeEnabled);
    }

    [Fact]
    public void Win32EcoQoSAndPowerStatus_DoNotThrowOnHostOs()
    {
        using var powerProvider = new Win32PowerStatusProvider();
        var snapshot = powerProvider.GetPowerStatus();
        Assert.InRange(snapshot.BatteryLifePercent, (byte)0, (byte)255);

        var eco = new Win32EcoQoSController(NullLogger<Win32EcoQoSController>.Instance);
        _ = eco.SetEcoMode(true);
        _ = eco.SetEcoMode(false);
    }
}
