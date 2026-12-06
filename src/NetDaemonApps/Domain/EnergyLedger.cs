namespace NetDaemonApps;

public sealed record EnergyPeriod(DateTimeOffset Start, DateTimeOffset End, EnergyEconomics Economics);

public sealed record EnergyDay(DateOnly Date, EnergyEconomics Economics);

public sealed record EnergyMonth(int Year, int Month, EnergyEconomics Economics);

public sealed record EnergyLedgerSnapshot(
    IReadOnlyList<EnergyPeriod> Recent,
    IReadOnlyList<EnergyDay> Days,
    DateOnly? SettledThrough);

/// <summary>
/// Holds the priced quarters of the last day and the totals of every calendar day. A day is
/// recalculated as a whole until it is settled, because its counters keep correcting the
/// quarters until the inverter has reported the full day.
/// </summary>
public sealed class EnergyLedger
{
    private static readonly TimeSpan RecentWindow = TimeSpan.FromHours(26);
    private readonly List<EnergyPeriod> _recent = [];
    private readonly SortedDictionary<DateOnly, EnergyEconomics> _days = [];

    /// <summary>The last day whose totals are final.</summary>
    public DateOnly? SettledThrough { get; private set; }

    public bool IsEmpty => _days.Count == 0;

    /// <summary>Replaces everything recorded for one day.</summary>
    public void ReplaceDay(DateOnly day, DateTimeOffset start, DateTimeOffset end, IReadOnlyList<EnergyPeriod> quarters)
    {
        ArgumentNullException.ThrowIfNull(quarters);
        if (day <= SettledThrough)
        {
            throw new ArgumentOutOfRangeException(nameof(day), day, $"The day is settled; days through {SettledThrough:O} are final.");
        }

        if (quarters.Any(quarter => quarter.Start < start || quarter.End > end || quarter.End <= quarter.Start))
        {
            throw new ArgumentOutOfRangeException(nameof(quarters), "Every quarter must lie within the day.");
        }

        _recent.RemoveAll(period => period.Start >= start && period.Start < end);
        _recent.AddRange(quarters);
        _recent.Sort((left, right) => left.Start.CompareTo(right.Start));
        var latest = _recent.Count == 0 ? end : _recent[^1].End;
        _recent.RemoveAll(period => period.End <= latest - RecentWindow);
        _days[day] = quarters.Aggregate(default(EnergyEconomics), (sum, quarter) => sum + quarter.Economics);
    }

    /// <summary>Marks a day and every day before it as final.</summary>
    public void Settle(DateOnly day)
    {
        if (SettledThrough is not { } settled || day > settled)
        {
            SettledThrough = day;
        }
    }

    /// <summary>Sums the intervals that ended within the period before <paramref name="now"/>.</summary>
    public EnergyEconomics Last(TimeSpan period, DateTimeOffset now) => _recent
        .Where(interval => interval.End > now - period && interval.End <= now)
        .Aggregate(default(EnergyEconomics), (sum, interval) => sum + interval.Economics);

    public IReadOnlyList<EnergyDay> Days(DateOnly from, DateOnly to) => _days
        .Where(day => day.Key >= from && day.Key <= to)
        .Select(day => new EnergyDay(day.Key, day.Value))
        .ToArray();

    public IReadOnlyList<EnergyMonth> Months(DateOnly from, DateOnly to) => _days
        .Where(day => day.Key >= from && day.Key <= to)
        .GroupBy(day => (day.Key.Year, day.Key.Month))
        .Select(month => new EnergyMonth(month.Key.Year, month.Key.Month,
            month.Aggregate(default(EnergyEconomics), (sum, day) => sum + day.Value)))
        .ToArray();

    public EnergyLedgerSnapshot ToSnapshot() => new(
        _recent.ToArray(),
        _days.Select(day => new EnergyDay(day.Key, day.Value)).ToArray(),
        SettledThrough);

    public static EnergyLedger FromSnapshot(EnergyLedgerSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var ledger = new EnergyLedger { SettledThrough = snapshot.SettledThrough };
        ledger._recent.AddRange(snapshot.Recent.OrderBy(period => period.Start));
        foreach (var day in snapshot.Days)
        {
            ledger._days[day.Date] = day.Economics;
        }

        return ledger;
    }
}
