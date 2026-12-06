namespace NetDaemonApps;

public enum ChristmasSeasonEdge
{
    None,
    Start,
    End,
}

/// <summary>
/// Swedish Christmas season: from the first Sunday of Advent through Tjugondag Knut (13 January).
/// </summary>
public static class ChristmasSeasonPolicy
{
    public static DateOnly FirstAdvent(int year)
    {
        // The fourth Sunday of Advent is the last Sunday on or before Christmas Eve.
        var christmasEve = new DateOnly(year, 12, 24);
        var fourthAdvent = christmasEve.AddDays(-(int)christmasEve.DayOfWeek);
        return fourthAdvent.AddDays(-21);
    }

    public static DateOnly TjugondagKnut(int year) => new(year, 1, 13);

    /// <summary>
    /// The season switches only on its edge days, so a manual override holds for the rest of the season.
    /// </summary>
    public static ChristmasSeasonEdge EdgeOn(DateOnly date)
    {
        if (date == FirstAdvent(date.Year))
        {
            return ChristmasSeasonEdge.Start;
        }

        return date == TjugondagKnut(date.Year).AddDays(1) ? ChristmasSeasonEdge.End : ChristmasSeasonEdge.None;
    }

    /// <summary>
    /// Christmas lights follow a room that turns on, except in night mode, where rooms only turn on for
    /// motion-triggered night lights.
    /// </summary>
    public static bool ShouldFollowTurnOn(bool seasonActive, string? houseMode) =>
        seasonActive && houseMode != HouseModeCodec.Night;

    public static bool ShouldSweepOff(string? houseMode) =>
        houseMode is HouseModeCodec.Day or HouseModeCodec.Night or HouseModeCodec.Morning;
}
