using FluentAssertions;

namespace NetDaemonApps.Tests;

public sealed class ChristmasSeasonPolicyTests
{
    [Theory]
    [InlineData(2022, 11, 27)]
    [InlineData(2023, 12, 3)]
    [InlineData(2024, 12, 1)]
    [InlineData(2025, 11, 30)]
    [InlineData(2026, 11, 29)]
    public void FirstAdvent_ShouldBeFourSundaysBeforeChristmasEve(int year, int month, int day)
    {
        ChristmasSeasonPolicy.FirstAdvent(year).Should().Be(new DateOnly(year, month, day));
    }

    [Theory]
    [InlineData(2026, 11, 29, ChristmasSeasonEdge.Start)]
    [InlineData(2027, 1, 14, ChristmasSeasonEdge.End)]
    [InlineData(2027, 1, 13, ChristmasSeasonEdge.None)]
    [InlineData(2026, 12, 5, ChristmasSeasonEdge.None)]
    [InlineData(2026, 11, 28, ChristmasSeasonEdge.None)]
    public void EdgeOn_ShouldStartAtFirstAdventAndEndAfterTjugondagKnut(
        int year,
        int month,
        int day,
        ChristmasSeasonEdge expected)
    {
        ChristmasSeasonPolicy.EdgeOn(new DateOnly(year, month, day)).Should().Be(expected);
    }

    [Theory]
    [InlineData(true, HouseModeCodec.Evening, true)]
    [InlineData(true, HouseModeCodec.Day, true)]
    [InlineData(true, HouseModeCodec.Cleaning, true)]
    [InlineData(true, HouseModeCodec.Night, false)]
    [InlineData(false, HouseModeCodec.Evening, false)]
    public void ShouldFollowTurnOn_ShouldRequireSeasonOutsideNightMode(
        bool seasonActive,
        string houseMode,
        bool expected)
    {
        ChristmasSeasonPolicy.ShouldFollowTurnOn(seasonActive, houseMode).Should().Be(expected);
    }

    [Theory]
    [InlineData(HouseModeCodec.Day, true)]
    [InlineData(HouseModeCodec.Night, true)]
    [InlineData(HouseModeCodec.Morning, true)]
    [InlineData(HouseModeCodec.Evening, false)]
    [InlineData(HouseModeCodec.Cleaning, false)]
    public void ShouldSweepOff_ShouldTurnOffOutsideEvening(string houseMode, bool expected)
    {
        ChristmasSeasonPolicy.ShouldSweepOff(houseMode).Should().Be(expected);
    }
}
