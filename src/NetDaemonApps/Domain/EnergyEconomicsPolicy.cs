namespace NetDaemonApps;

/// <summary>Energy in kWh that moved during one interval, as reported by the inverter.</summary>
public readonly record struct EnergyFlows(
    decimal Solar,
    decimal Home,
    decimal Import,
    decimal Export,
    decimal Charge,
    decimal Discharge)
{
    /// <summary>Energy that entered the system but never reached the house, the grid or the battery.</summary>
    public decimal SystemLoss => Import + Solar + Discharge - Export - Charge - Home;

    public static EnergyFlows operator +(EnergyFlows left, EnergyFlows right) => new(
        left.Solar + right.Solar,
        left.Home + right.Home,
        left.Import + right.Import,
        left.Export + right.Export,
        left.Charge + right.Charge,
        left.Discharge + right.Discharge);
}

/// <summary>Per-kWh prices on top of the spot price, all in SEK and excluding VAT.</summary>
public sealed record ElectricityTariff(
    decimal SupplierAdditionSekPerKwh,
    decimal GridTransferSekPerKwh,
    decimal EnergyTaxSekPerKwh,
    decimal VatRate,
    decimal SellAdditionSekPerKwh)
{
    public decimal BuyAdditionSekPerKwh => SupplierAdditionSekPerKwh + GridTransferSekPerKwh + EnergyTaxSekPerKwh;

    public decimal BuyPrice(decimal spotSekPerKwh) => (spotSekPerKwh + BuyAdditionSekPerKwh) * (1 + VatRate);

    public decimal SellPrice(decimal spotSekPerKwh) => spotSekPerKwh + SellAdditionSekPerKwh;
}

/// <summary>Money in SEK, including VAT. Positive savings mean the system made electricity cheaper.</summary>
public readonly record struct EnergyEconomics(
    decimal SolarSavings,
    decimal BatterySavings,
    decimal SystemSavings,
    decimal ActualCost,
    decimal CostWithoutSystem,
    decimal SolarKwh,
    decimal ChargedKwh,
    decimal DischargedKwh,
    decimal SystemLossKwh,
    decimal ChargeSpotSek,
    decimal DischargeSpotSek)
{
    public decimal NetSavings => SolarSavings + BatterySavings + SystemSavings;

    public static EnergyEconomics operator +(EnergyEconomics left, EnergyEconomics right) => new(
        left.SolarSavings + right.SolarSavings,
        left.BatterySavings + right.BatterySavings,
        left.SystemSavings + right.SystemSavings,
        left.ActualCost + right.ActualCost,
        left.CostWithoutSystem + right.CostWithoutSystem,
        left.SolarKwh + right.SolarKwh,
        left.ChargedKwh + right.ChargedKwh,
        left.DischargedKwh + right.DischargedKwh,
        left.SystemLossKwh + right.SystemLossKwh,
        left.ChargeSpotSek + right.ChargeSpotSek,
        left.DischargeSpotSek + right.DischargeSpotSek);
}

/// <summary>
/// Compares the actual electricity cost with two counterfactual houses: one without solar and
/// battery, and one with solar but no battery. The battery is valued by its measured energy flows
/// alone: every kWh charged costs what it was bought or forgone at in that interval, and every kWh
/// discharged saves the buy price of that interval. Energy that never comes back out, whether lost
/// in conversion, used by the battery itself or still stored, is therefore never credited, and the
/// estimated state of charge is not trusted.
/// </summary>
public static class EnergyEconomicsPolicy
{
    public static EnergyEconomics Evaluate(EnergyFlows flows, decimal spotSekPerKwh, ElectricityTariff tariff)
    {
        ArgumentNullException.ThrowIfNull(tariff);

        var buy = tariff.BuyPrice(spotSekPerKwh);
        var sell = tariff.SellPrice(spotSekPerKwh);

        var direct = Math.Min(flows.Solar, flows.Home);
        var withoutSystem = flows.Home * buy;
        var solarOnly = (flows.Home - direct) * buy - (flows.Solar - direct) * sell;
        var actual = flows.Import * buy - flows.Export * sell;
        var lossCost = flows.SystemLoss * buy;

        return new EnergyEconomics(
            SolarSavings: withoutSystem - solarOnly,
            BatterySavings: solarOnly - actual + lossCost,
            SystemSavings: -lossCost,
            ActualCost: actual,
            CostWithoutSystem: withoutSystem,
            SolarKwh: flows.Solar,
            ChargedKwh: flows.Charge,
            DischargedKwh: flows.Discharge,
            SystemLossKwh: flows.SystemLoss,
            ChargeSpotSek: flows.Charge * spotSekPerKwh,
            DischargeSpotSek: flows.Discharge * spotSekPerKwh);
    }
}
