using FluentAssertions;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging;
using NetDaemon.Extensions.Scheduler;
using NetDaemon.HassModel.Entities;
using NetDaemonApps.Tests.Helpers;
using NSubstitute;
using System.Linq;

namespace NetDaemonApps.Tests;

public sealed class ChristmasLightManagerTests
{
    private const string TvRoomGroup = "light.tvrummet";
    private const string KitchenGroup = "light.kok";
    private const string SeasonSwitch = "input_boolean.julsasong";
    private const string HouseMode = "input_select.house_mode_select";
    private const string TvRoomTree = "switch.julbelysning_tvrummet";
    private const string KitchenStar = "light.julstjarna_kok";
    private const string UnplacedLights = "switch.julbelysning_utan_rum";

    private readonly AppTestContext _context = AppTestContext.New();
    private readonly IChristmasLightDirectory _directory = Substitute.For<IChristmasLightDirectory>();
    private readonly INetDaemonScheduler _scheduler = Substitute.For<INetDaemonScheduler>();
    private Action? _dailySeasonCheck;

    public ChristmasLightManagerTests()
    {
        _directory.GetLabelledLights("julbelysning").Returns(
        [
            new ChristmasLight(TvRoomTree, "tv_rummet"),
            new ChristmasLight(KitchenStar, "kok"),
            new ChristmasLight(UnplacedLights, null),
        ]);
        _directory.GetAreaId(TvRoomGroup).Returns("tv_rummet");
        _directory.GetAreaId(KitchenGroup).Returns("kok");

        _scheduler.RunEvery(TimeSpan.FromDays(1), Arg.Any<DateTimeOffset>(), Arg.Do<Action>(action => _dailySeasonCheck = action))
            .Returns(Substitute.For<IDisposable>());

        _context.WithEntityState(SeasonSwitch, "on");
        _context.WithEntityState(HouseMode, HouseModeCodec.Evening);
    }

    [Fact]
    public async Task RoomGroup_ShouldTurnOffChristmasLightsInItsArea_WhenItTurnsOff()
    {
        await StartAsync();

        _context.ChangeStateFor(TvRoomGroup).FromState("on").ToState("off");

        VerifyCalled("turn_off", TvRoomTree);
    }

    [Fact]
    public async Task RoomGroup_ShouldTurnOnChristmasLightsInItsArea_WhenItTurnsOnDuringTheSeason()
    {
        await StartAsync();

        _context.ChangeStateFor(TvRoomGroup).FromState("off").ToState("on");

        VerifyCalled("turn_on", TvRoomTree);
    }

    [Fact]
    public async Task RoomGroup_ShouldLeaveChristmasLightsOff_WhenItTurnsOnInNightMode()
    {
        _context.WithEntityState(HouseMode, HouseModeCodec.Night);
        await StartAsync();

        _context.ChangeStateFor(KitchenGroup).FromState("off").ToState("on");

        VerifyNotCalled("turn_on");
    }

    [Fact]
    public async Task RoomGroup_ShouldLeaveChristmasLightsOff_WhenItTurnsOnOutsideTheSeason()
    {
        _context.WithEntityState(SeasonSwitch, "off");
        await StartAsync();

        _context.ChangeStateFor(TvRoomGroup).FromState("off").ToState("on");

        VerifyNotCalled("turn_on");
    }

    [Fact]
    public async Task RoomGroup_ShouldNotControlChristmasLights_WhenTheGroupHasNoArea()
    {
        _directory.GetAreaId(TvRoomGroup).Returns((string?)null);
        await StartAsync();

        _context.ChangeStateFor(TvRoomGroup).FromState("on").ToState("off");

        VerifyNotCalled("turn_off");
    }

    [Fact]
    public async Task SeasonSwitch_ShouldTurnOnChristmasLightsInLitRoomsOnly_WhenTheSeasonStarts()
    {
        _context.WithEntityState(TvRoomGroup, "on");
        _context.WithEntityState(KitchenGroup, "off");
        await StartAsync();

        _context.ChangeStateFor(SeasonSwitch).FromState("off").ToState("on");

        VerifyCalled("turn_on", TvRoomTree);
    }

    [Fact]
    public async Task SeasonSwitch_ShouldTurnOffAllChristmasLights_WhenTheSeasonEnds()
    {
        await StartAsync();

        _context.ChangeStateFor(SeasonSwitch).FromState("on").ToState("off");

        VerifyCalled("turn_off", TvRoomTree, KitchenStar, UnplacedLights);
    }

    [Theory]
    [InlineData(HouseModeCodec.Day)]
    [InlineData(HouseModeCodec.Night)]
    [InlineData(HouseModeCodec.Morning)]
    public async Task HouseMode_ShouldTurnOffAllChristmasLights_WhenEveningEnds(string houseMode)
    {
        await StartAsync();

        _context.ChangeStateFor(HouseMode).FromState(HouseModeCodec.Evening).ToState(houseMode);

        VerifyCalled("turn_off", TvRoomTree, KitchenStar, UnplacedLights);
    }

    [Theory]
    [InlineData(2026, 11, 29, "turn_on")]
    [InlineData(2027, 1, 14, "turn_off")]
    public async Task DailySeasonCheck_ShouldSwitchTheSeason_OnItsEdgeDays(int year, int month, int day, string service)
    {
        await StartAsync(new DateTimeOffset(year, month, day, 0, 5, 0, TimeSpan.Zero));

        _dailySeasonCheck.Should().NotBeNull();
        _dailySeasonCheck!();

        _context.HaContext.Received(1).CallService(
            "input_boolean",
            service,
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Single() == SeasonSwitch),
            Arg.Any<object?>());
    }

    [Fact]
    public async Task DailySeasonCheck_ShouldKeepManualChoice_InTheMiddleOfTheSeason()
    {
        await StartAsync(new DateTimeOffset(2026, 12, 5, 0, 5, 0, TimeSpan.Zero));

        _dailySeasonCheck!();

        _context.HaContext.DidNotReceive().CallService(
            "input_boolean",
            Arg.Any<string>(),
            Arg.Any<ServiceTarget?>(),
            Arg.Any<object?>());
    }

    private async Task StartAsync(DateTimeOffset? now = null)
    {
        var currentTime = now ?? new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);
        _scheduler.Now.Returns(currentTime);
        var configuration = new ChristmasLightsConfiguration
        {
            SeasonSwitch = new InputBooleanEntity(_context.HaContext, SeasonSwitch),
            HouseModeSelect = new InputSelectEntity(_context.HaContext, HouseMode),
            RoomGroups =
            [
                new LightEntity(_context.HaContext, TvRoomGroup),
                new LightEntity(_context.HaContext, KitchenGroup),
            ],
        };
        var app = new ChristmasLightManager(
            _context.HaContext,
            new FakeAppConfig<ChristmasLightsConfiguration>(configuration),
            _directory,
            _scheduler,
            new FixedTimeProvider(currentTime),
            Substitute.For<ILogger<ChristmasLightManager>>());
        await app.InitializeAsync(CancellationToken.None);
    }

    private void VerifyCalled(string service, params string[] entityIds) =>
        _context.HaContext.Received(1).CallService(
            "homeassistant",
            service,
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Order().SequenceEqual(entityIds.Order())),
            Arg.Any<object?>());

    private void VerifyNotCalled(string service) =>
        _context.HaContext.DidNotReceive().CallService(
            "homeassistant",
            service,
            Arg.Any<ServiceTarget?>(),
            Arg.Any<object?>());

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
