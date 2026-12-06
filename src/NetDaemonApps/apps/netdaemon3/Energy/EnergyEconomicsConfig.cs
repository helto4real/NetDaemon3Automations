using System.IO;

namespace NetDaemonApps;

/// <summary>Tariff from the E.ON invoice. Per-kWh amounts are in öre and exclude VAT.</summary>
public sealed class EnergyEconomicsConfig
{
    public decimal SupplierVariableCostsOrePerKwh { get; init; } = 7.31m;
    public decimal SupplierMarkupOrePerKwh { get; init; } = 4.00m;
    public decimal GridTransferOrePerKwh { get; init; } = 21.04m;
    public decimal EnergyTaxOrePerKwh { get; init; } = 36.00m;
    public decimal VatRate { get; init; } = 0.25m;
    public decimal SellMarkupOrePerKwh { get; init; }
    public decimal GridBenefitOrePerKwh { get; init; }
    public GridMetering GridMetering { get; init; } = GridMetering.PhaseSummed;
    public string LedgerPath { get; init; } = "/config/netdaemon-energy/energiekonomi.json";
    public DateOnly? BackfillFrom { get; init; }

    internal ElectricityTariff Tariff => new(
        (SupplierVariableCostsOrePerKwh + SupplierMarkupOrePerKwh) / 100m,
        GridTransferOrePerKwh / 100m,
        EnergyTaxOrePerKwh / 100m,
        VatRate,
        (SellMarkupOrePerKwh + GridBenefitOrePerKwh) / 100m);

    internal void Validate()
    {
        ArgumentOutOfRangeException.ThrowIfNegative(SupplierVariableCostsOrePerKwh);
        ArgumentOutOfRangeException.ThrowIfNegative(SupplierMarkupOrePerKwh);
        ArgumentOutOfRangeException.ThrowIfNegative(GridTransferOrePerKwh);
        ArgumentOutOfRangeException.ThrowIfNegative(EnergyTaxOrePerKwh);
        ArgumentOutOfRangeException.ThrowIfNegative(GridBenefitOrePerKwh);
        if (!Enum.IsDefined(GridMetering))
        {
            throw new ArgumentOutOfRangeException(nameof(GridMetering), GridMetering, "Use PhaseSummed or Counters.");
        }


        if (VatRate is < 0 or >= 1)
        {
            throw new ArgumentOutOfRangeException(nameof(VatRate), VatRate, "VAT is a fraction, for example 0.25.");
        }

        if (!Path.IsPathFullyQualified(LedgerPath))
        {
            throw new ArgumentException("LedgerPath must be an absolute, persistent path.", nameof(LedgerPath));
        }
    }
}
