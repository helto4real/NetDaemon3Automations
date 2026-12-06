using System.Linq;
using FluentAssertions;

namespace NetDaemonApps.Tests;

public sealed class EnergyLedgerTests
{
    private static readonly DateOnly November30 = new(2026, 11, 30);
    private static readonly DateOnly December1 = new(2026, 12, 1);
    private static readonly DateTimeOffset Midnight = new(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(1));

    [Fact]
    public void ReplaceDay_ShouldReplaceTheDaysTotals_WhenTheDayIsRecalculated()
    {
        var ledger = new EnergyLedger();
        ledger.ReplaceDay(November30, Midnight.AddDays(-1), Midnight, [Quarter(Midnight.AddHours(-2), 1)]);
        ledger.ReplaceDay(December1, Midnight, Midnight.AddDays(1), [Quarter(Midnight, 2)]);

        ledger.ReplaceDay(November30, Midnight.AddDays(-1), Midnight, [Quarter(Midnight.AddHours(-2), 3), Quarter(Midnight.AddHours(-1), 1)]);

        ledger.Days(November30, December1).Select(day => (day.Date, day.Economics.SolarSavings))
            .Should().Equal((November30, 4m), (December1, 2m));
        ledger.Months(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)).Select(month => (month.Month, month.Economics.SolarSavings))
            .Should().Equal((11, 4m), (12, 2m));
        ledger.Last(TimeSpan.FromDays(1), Midnight.AddMinutes(15)).SolarSavings.Should().Be(6m);
    }

    [Fact]
    public void Last_ShouldSumOnlyIntervalsEndingInsideTheWindow()
    {
        var ledger = new EnergyLedger();
        ledger.ReplaceDay(November30, Midnight.AddDays(-1), Midnight, [Quarter(Midnight.AddHours(-23), 1), Quarter(Midnight.AddHours(-1), 2)]);
        ledger.ReplaceDay(December1, Midnight, Midnight.AddDays(1), [Quarter(Midnight.AddHours(1), 4)]);

        ledger.Last(TimeSpan.FromDays(1), Midnight.AddHours(1).AddMinutes(15)).SolarSavings.Should().Be(6m);
    }

    [Fact]
    public void ReplaceDay_ShouldReject_WhenTheDayIsSettled()
    {
        var ledger = new EnergyLedger();
        ledger.Settle(November30);

        var replace = () => ledger.ReplaceDay(November30, Midnight.AddDays(-1), Midnight, [Quarter(Midnight.AddHours(-1), 1)]);

        replace.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void FromSnapshot_ShouldRestoreTotalsAndSettlement()
    {
        var ledger = new EnergyLedger();
        ledger.ReplaceDay(November30, Midnight.AddDays(-1), Midnight, [Quarter(Midnight.AddHours(-1), 1.5m)]);
        ledger.Settle(November30);

        var restored = EnergyLedger.FromSnapshot(ledger.ToSnapshot());

        restored.SettledThrough.Should().Be(November30);
        restored.Last(TimeSpan.FromDays(1), Midnight).SolarSavings.Should().Be(1.5m);
        restored.Days(DateOnly.MinValue, DateOnly.MaxValue).Should().ContainSingle();
    }

    private static EnergyPeriod Quarter(DateTimeOffset start, decimal solarSavings) =>
        new(start, start.AddMinutes(15), new EnergyEconomics(solarSavings, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
}
