namespace NetDaemonApps;

/// <summary>How the billing meter counts grid energy when the phases flow in different directions.</summary>
public enum GridMetering
{
    /// <summary>
    /// The billing meter sums the phases, so export on one phase cancels import on another. Only
    /// export that is visible in the summed grid power is sold; the rest never left the house.
    /// </summary>
    PhaseSummed,

    /// <summary>The inverter's import and export counters are billed as they are.</summary>
    Counters,
}

/// <summary>Mean power in W over one statistics period. Grid power is positive when exporting, battery power when charging.</summary>
public readonly record struct PowerSample(
    DateTimeOffset Start,
    TimeSpan Duration,
    decimal SolarWatts,
    decimal HomeWatts,
    decimal GridWatts,
    decimal BatteryWatts)
{
    public DateTimeOffset End => Start + Duration;
}

/// <summary>
/// Places measured energy in time. The inverter's counters say how much energy moved during a day;
/// the five-minute power statistics say when. Each counter total is spread over the quarters in
/// proportion to its power profile, so every kWh is priced in the quarter it actually moved.
/// </summary>
public static class EnergyProfilePolicy
{
    /// <summary>Integrates power samples into energy per quarter, splitting samples that span several quarters.</summary>
    public static EnergyFlows[] Shape(IReadOnlyList<DateTimeOffset> quarterStarts, TimeSpan quarter, IEnumerable<PowerSample> samples)
    {
        ArgumentNullException.ThrowIfNull(quarterStarts);
        ArgumentNullException.ThrowIfNull(samples);
        var shape = new EnergyFlows[quarterStarts.Count];
        if (shape.Length == 0)
        {
            return shape;
        }

        var first = quarterStarts[0];
        foreach (var sample in samples)
        {
            if (sample.Duration <= TimeSpan.Zero)
            {
                continue;
            }

            var index = Math.Max(0, (int)Math.Floor((sample.Start - first) / quarter));
            for (; index < shape.Length; index++)
            {
                var start = quarterStarts[index];
                if (start >= sample.End)
                {
                    break;
                }

                var overlap = Min(start + quarter, sample.End) - Max(start, sample.Start);
                if (overlap > TimeSpan.Zero)
                {
                    shape[index] += Energy(sample, overlap);
                }
            }
        }

        return shape;
    }

    /// <summary>Spreads the measured totals over the quarters in proportion to the power profile.</summary>
    public static EnergyFlows[] Distribute(IReadOnlyList<EnergyFlows> shape, EnergyFlows measured, GridMetering metering)
    {
        ArgumentNullException.ThrowIfNull(shape);
        if (shape.Count == 0)
        {
            return [];
        }

        var solar = Scale(shape, flows => flows.Solar, measured.Solar);
        var home = Scale(shape, flows => flows.Home, measured.Home);
        var charge = Scale(shape, flows => flows.Charge, measured.Charge);
        var discharge = Scale(shape, flows => flows.Discharge, measured.Discharge);

        // Export the summed grid power cannot see happened on single phases or between samples.
        var visibleExport = Math.Min(measured.Export, shape.Sum(flows => flows.Export));
        var hiddenExport = measured.Export - visibleExport;
        var export = Scale(shape, flows => flows.Export, visibleExport);
        var import = Scale(shape, flows => flows.Import, Math.Max(0, measured.Import - hiddenExport));
        if (metering == GridMetering.Counters && hiddenExport > 0)
        {
            // The battery inverter feeds all phases evenly, so the hidden export follows battery activity.
            var weights = shape.Select(flows => flows.Charge + flows.Discharge).ToArray();
            var hidden = Scale(weights, hiddenExport);
            for (var index = 0; index < shape.Count; index++)
            {
                export[index] += hidden[index];
                import[index] += hidden[index];
            }
        }

        return Enumerable.Range(0, shape.Count)
            .Select(index => new EnergyFlows(solar[index], home[index], import[index], export[index], charge[index], discharge[index]))
            .ToArray();
    }

    private static EnergyFlows Energy(PowerSample sample, TimeSpan duration)
    {
        // Multiply before dividing so whole minutes stay exact in decimal.
        decimal Kwh(decimal watts) => Math.Max(0, watts) * duration.Ticks / TimeSpan.TicksPerHour / 1000m;
        return new EnergyFlows(
            Solar: Kwh(sample.SolarWatts),
            Home: Kwh(sample.HomeWatts),
            Import: Kwh(-sample.GridWatts),
            Export: Kwh(sample.GridWatts),
            Charge: Kwh(sample.BatteryWatts),
            Discharge: Kwh(-sample.BatteryWatts));
    }

    private static decimal[] Scale(IReadOnlyList<EnergyFlows> shape, Func<EnergyFlows, decimal> channel, decimal total) =>
        Scale(shape.Select(channel).ToArray(), total);

    // With no profile at all, the energy is spread evenly rather than dropped.
    private static decimal[] Scale(decimal[] weights, decimal total)
    {
        if (total <= 0)
        {
            return new decimal[weights.Length];
        }

        var sum = weights.Sum();
        return sum > 0
            ? weights.Select(weight => weight * total / sum).ToArray()
            : weights.Select(_ => total / weights.Length).ToArray();
    }

    private static DateTimeOffset Min(DateTimeOffset left, DateTimeOffset right) => left < right ? left : right;

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;
}
