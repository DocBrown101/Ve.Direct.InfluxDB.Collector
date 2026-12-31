namespace Tests;

using Ve.Direct.InfluxDB.Collector.Metrics;
using Xunit;

public sealed class MetricsTransmissionModelTests
{
    [Fact]
    public void CalculateMissingMetrics_DerivesPowerAndPanelCurrent()
    {
        var model = new MetricsTransmissionModel("HQ123456")
        {
            BatteryVoltageMillivolts = 12800,
            BatteryCurrentMilliamps = 1660,
            LoadCurrentMilliamps = 1660,
            PanelPowerWatts = 231,
            PanelVoltageMillivolts = 40000
        };

        model.CalculateMissingMetrics();

        Assert.Equal(21248, model.CalculatedBatteryPowerMilliwatts);
        Assert.Equal(21248, model.CalculatedLoadPowerMilliwatts);
        Assert.Equal(5775, model.CalculatedPanelCurrentMilliamps);
    }

    [Theory]
    [InlineData(1, -500, null, 500, 6400)]
    [InlineData(1, -500, 0, 500, 6400)]
    [InlineData(1, -500, 250, 500, 6400)]
    [InlineData(1, -500, 500, 500, 6400)]
    [InlineData(1, -500, 750, 750, 9600)]
    [InlineData(1, 500, 250, 250, 3200)]
    [InlineData(0, -500, 0, 0, 0)]
    public void CalculateMissingMetrics_UsesDischargeAsMinimumLoadWhenOutputIsOn(
        int loadState, int batteryCurrent, int? loadCurrent, int expectedCurrent, int expectedPower)
    {
        var model = new MetricsTransmissionModel("HQ123456")
        {
            BatteryVoltageMillivolts = 12800,
            BatteryCurrentMilliamps = batteryCurrent,
            LoadCurrentMilliamps = loadCurrent,
            LoadState = loadState
        };

        model.CalculateMissingMetrics();

        Assert.Equal(expectedCurrent, model.LoadCurrentMilliamps);
        Assert.Equal(expectedPower, model.CalculatedLoadPowerMilliwatts);
    }
}
