using System.Linq;
using FluentAssertions;

namespace NetDaemonApps.Tests;

public sealed class EnergyProfileTests
{
    private static readonly DateTimeOffset Midnight = new(2026, 11, 24, 0, 0, 0, TimeSpan.FromHours(1));
    private static readonly TimeSpan Quarter = TimeSpan.FromMinutes(15);
    private static readonly DateTimeOffset[] Quarters = Enumerable.Range(0, 8).Select(index => Midnight + index * Quarter).ToArray();

    [Fact]
    public void Shape_ShouldPlaceFiveMinuteSamplesInTheirQuarter_WithSignedGridAndBatteryPower()
    {
        var samples = new[]
        {
            Sample(Midnight.AddMinutes(20), FiveMinutes, grid: -6000, battery: 6000),
            Sample(Midnight.AddMinutes(95), FiveMinutes, home: 1200, grid: 600, battery: -1800, solar: 0),
        };

        var shape = EnergyProfilePolicy.Shape(Quarters, Quarter, samples);

        shape[1].Should().Be(new EnergyFlows(0, 0, Import: 0.5m, 0, Charge: 0.5m, 0));
        shape[6].Should().Be(new EnergyFlows(0, Home: 0.1m, 0, Export: 0.05m, 0, Discharge: 0.15m));
        shape.Where((_, index) => index is not 1 and not 6).Should().AllBeEquivalentTo(default(EnergyFlows));
    }

    [Fact]
    public void Shape_ShouldSplitAnHourlySampleOverItsQuarters()
    {
        var shape = EnergyProfilePolicy.Shape(Quarters, Quarter, [Sample(Midnight.AddHours(1), TimeSpan.FromHours(1), home: 2000)]);

        shape.Select(flows => flows.Home).Should().Equal(0, 0, 0, 0, 0.5m, 0.5m, 0.5m, 0.5m);
    }

    [Fact]
    public void Distribute_ShouldMatchTheCounters_WhileKeepingThePowerProfile()
    {
        EnergyFlows[] shape = [new(0, 1, 1, 0, 0, 0), new(0, 1, 3, 0, 2, 0), new(0, 2, 0, 0, 0, 2)];

        var flows = EnergyProfilePolicy.Distribute(shape, new EnergyFlows(0, 4.4m, 4.4m, 0, 2.2m, 2), GridMetering.PhaseSummed);

        flows.Select(quarter => quarter.Home).Should().Equal(1.1m, 1.1m, 2.2m);
        flows.Select(quarter => quarter.Import).Should().Equal(1.1m, 3.3m, 0);
        flows.Select(quarter => quarter.Charge).Should().Equal(0, 2.2m, 0);
        flows.Select(quarter => quarter.Discharge).Should().Equal(0, 0, 2);
    }

    [Fact]
    public void Distribute_ShouldSpreadEvenly_WhenThereIsNoPowerProfile()
    {
        var flows = EnergyProfilePolicy.Distribute(new EnergyFlows[4], new EnergyFlows(Solar: 1, 0, 0, 0, 0, 0), GridMetering.PhaseSummed);

        flows.Select(quarter => quarter.Solar).Should().Equal(0.25m, 0.25m, 0.25m, 0.25m);
    }

    [Fact]
    public void Distribute_ShouldDropExportThePhasesCancel_WhenTheMeterSumsThePhases()
    {
        EnergyFlows[] shape = [new(0, 1, 1, 0, 0, 0), new(0, 1, 0, 0, 0, 1)];

        var flows = EnergyProfilePolicy.Distribute(shape, new EnergyFlows(0, 2, 1.5m, 0.5m, 0, 1), GridMetering.PhaseSummed);

        flows.Sum(quarter => quarter.Export).Should().Be(0);
        flows.Select(quarter => quarter.Import).Should().Equal(1, 0);
    }

    [Fact]
    public void Distribute_ShouldBillHiddenExportWhereTheBatteryWorks_WhenTheCountersAreBilled()
    {
        EnergyFlows[] shape = [new(0, 1, 1, 0, 0, 0), new(0, 1, 0, 0, 0, 1)];

        var flows = EnergyProfilePolicy.Distribute(shape, new EnergyFlows(0, 2, 1.5m, 0.5m, 0, 1), GridMetering.Counters);

        flows.Select(quarter => quarter.Export).Should().Equal(0, 0.5m);
        flows.Select(quarter => quarter.Import).Should().Equal(1, 0.5m);
    }

    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);

    private static PowerSample Sample(DateTimeOffset start, TimeSpan duration,
        decimal home = 0, decimal grid = 0, decimal battery = 0, decimal solar = 0) =>
        new(start, duration, solar, home, grid, battery);
}
