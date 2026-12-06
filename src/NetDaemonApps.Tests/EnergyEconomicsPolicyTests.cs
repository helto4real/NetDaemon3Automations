using FluentAssertions;

namespace NetDaemonApps.Tests;

public sealed class EnergyEconomicsPolicyTests
{
    // E.ON invoice for October 2026: 7.31 + 4.00 öre supplier, 21.04 öre transfer, 36.00 öre tax, 25 % VAT.
    private static readonly ElectricityTariff Tariff = new(0.1131m, 0.2104m, 0.36m, 0.25m, 0.02m);

    [Fact]
    public void BuyPrice_ShouldMatchInvoice_WhenSpotIsOctoberAverage()
    {
        Tariff.BuyPrice(0.365m).Should().Be(1.310625m);
        Tariff.SellPrice(0.365m).Should().Be(0.385m);
    }

    [Fact]
    public void Evaluate_ShouldCreditSolarAtBuyPrice_WhenSolarCoversTheHouse()
    {
        var result = Evaluate(new EnergyFlows(Solar: 2, Home: 2, Import: 0, Export: 0, Charge: 0, Discharge: 0), 0.5m);

        result.SolarSavings.Should().Be(2 * Tariff.BuyPrice(0.5m));
        result.BatterySavings.Should().Be(0);
        result.SystemSavings.Should().Be(0);
        result.ActualCost.Should().Be(0);
    }

    [Fact]
    public void Evaluate_ShouldCreditExportAtSellPrice_WhenSolarExceedsTheHouse()
    {
        var result = Evaluate(new EnergyFlows(Solar: 3, Home: 1, Import: 0, Export: 2, Charge: 0, Discharge: 0), 0.5m);

        result.SolarSavings.Should().Be(Tariff.BuyPrice(0.5m) + 2 * Tariff.SellPrice(0.5m));
        result.ActualCost.Should().Be(-2 * Tariff.SellPrice(0.5m));
        result.BatterySavings.Should().Be(0);
    }

    [Fact]
    public void Evaluate_ShouldChargeTheBuyPrice_WhenTheBatteryChargesFromTheGrid()
    {
        var result = Evaluate(new EnergyFlows(Solar: 0, Home: 1, Import: 3, Export: 0, Charge: 2, Discharge: 0), 0.3m);

        result.BatterySavings.Should().Be(-2 * Tariff.BuyPrice(0.3m));
        result.ActualCost.Should().Be(3 * Tariff.BuyPrice(0.3m));
        result.NetSavings.Should().Be(result.CostWithoutSystem - result.ActualCost);
    }

    [Fact]
    public void Evaluate_ShouldChargeTheForgoneSellPrice_WhenSurplusSolarChargesTheBattery()
    {
        var result = Evaluate(new EnergyFlows(Solar: 4, Home: 1, Import: 0, Export: 1, Charge: 2, Discharge: 0), 0.2m);

        result.BatterySavings.Should().Be(-2 * Tariff.SellPrice(0.2m));
        result.SolarSavings.Should().Be(Tariff.BuyPrice(0.2m) + 3 * Tariff.SellPrice(0.2m));
    }

    [Fact]
    public void Evaluate_ShouldCreditTheBuyPrice_WhenTheBatteryCoversTheHouse()
    {
        var result = Evaluate(new EnergyFlows(Solar: 0, Home: 9.5m, Import: 0, Export: 0, Charge: 0, Discharge: 9.5m), 0.8m);

        result.BatterySavings.Should().Be(9.5m * Tariff.BuyPrice(0.8m));
        result.ActualCost.Should().Be(0);
    }

    [Fact]
    public void Evaluate_ShouldNeverCreditEnergy_ThatDoesNotComeBackOut()
    {
        var charged = Evaluate(new EnergyFlows(Solar: 0, Home: 1, Import: 11, Export: 0, Charge: 10, Discharge: 0), 0.30m);
        var used = Evaluate(new EnergyFlows(Solar: 0, Home: 8, Import: 0, Export: 0, Charge: 0, Discharge: 8), 0.80m);

        (charged.BatterySavings + used.BatterySavings).Should().Be(8 * Tariff.BuyPrice(0.80m) - 10 * Tariff.BuyPrice(0.30m));
    }

    [Fact]
    public void Evaluate_ShouldChargeLossToTheSystem_WhenEnergyDisappearsOutsideTheBattery()
    {
        var result = Evaluate(new EnergyFlows(Solar: 0, Home: 1, Import: 1.2m, Export: 0, Charge: 0, Discharge: 0), 1m);

        result.SystemLossKwh.Should().Be(0.2m);
        result.SystemSavings.Should().Be(-0.2m * Tariff.BuyPrice(1m));
        result.BatterySavings.Should().Be(0);
        result.NetSavings.Should().Be(result.CostWithoutSystem - result.ActualCost);
    }

    private static EnergyEconomics Evaluate(EnergyFlows flows, decimal spot) =>
        EnergyEconomicsPolicy.Evaluate(flows, spot, Tariff);
}
