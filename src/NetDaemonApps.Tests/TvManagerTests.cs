using FluentAssertions;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel.Entities;
using NetDaemonApps.Tests.Helpers;
using NSubstitute;
using System.Linq;
using System.Text.Json;

namespace NetDaemonApps.Tests;

public sealed class TvManagerTests
{
    private const string Sofa = "binary_sensor.tvrumm_eprl_occupancy";
    private const string OtherZone = "binary_sensor.tvrum_soffa_eprl_occupancy";
    private const string Room = "binary_sensor.tvrum_eprl_occupancy";
    private static readonly TimeSpan Vacancy = TimeSpan.FromMinutes(20);

    private readonly AppTestContext _context = AppTestContext.New();
    private readonly ILogger<TvManager> _logger = Substitute.For<ILogger<TvManager>>();

    [Fact]
    public async Task TvManager_ShouldTurnOffShield_WhenHarmonyPowersOff()
    {
        await StartAsync();

        _context.ChangeStateFor("remote.tvrummet")
            .FromHassState(RemoteState("TV"))
            .ToHassState(RemoteState("PowerOff"));

        VerifyCalled("media_player", "turn_off", "media_player.tv_nere_2");
    }

    [Fact]
    public async Task TvManager_ShouldTurnOffTvSystem_WhenTheSofaHasBeenEmpty()
    {
        await StartAsync();

        _context.ChangeStateFor(Sofa).FromState("on").ToState("off");
        _context.Scheduler.AdvanceBy(Vacancy.Ticks);

        VerifyCalled("remote", "turn_off", "remote.tvrummet");
    }

    [Fact]
    public async Task TvManager_ShouldKeepTvSystemOn_WhenOnlyTheRestOfTheRoomIsEmpty()
    {
        await StartAsync();

        _context.ChangeStateFor(OtherZone).FromState("on").ToState("off");
        _context.ChangeStateFor(Room).FromState("on").ToState("off");
        _context.Scheduler.AdvanceBy(Vacancy.Ticks);

        _context.HaContext.DidNotReceive().CallService(
            "remote",
            "turn_off",
            Arg.Any<ServiceTarget?>(),
            Arg.Any<object?>());
    }

    [Fact]
    public async Task TvManager_ShouldKeepTvSystemOn_WhenSomeoneReturnsToTheSofaInTime()
    {
        await StartAsync();

        _context.ChangeStateFor(Sofa).FromState("on").ToState("off");
        _context.Scheduler.AdvanceBy((Vacancy - TimeSpan.FromMinutes(1)).Ticks);
        _context.ChangeStateFor(Sofa).FromState("off").ToState("on");
        _context.Scheduler.AdvanceBy(Vacancy.Ticks);

        _context.HaContext.DidNotReceive().CallService(
            "remote",
            "turn_off",
            Arg.Any<ServiceTarget?>(),
            Arg.Any<object?>());
    }

    [Fact]
    public void TvManager_ShouldThrow_WhenSofaOccupancyIsMissing()
    {
        var act = () => CreateApp(new TvConfig { CommandDelay = TimeSpan.Zero, RoomVacancyTimeout = Vacancy });

        act.Should().Throw<ArgumentNullException>().WithParameterName("_config.SofaOccupancy");
    }

    private async Task StartAsync()
    {
        var app = CreateApp(new TvConfig
        {
            SofaOccupancy = new BinarySensorEntity(_context.HaContext, Sofa),
            CommandDelay = TimeSpan.Zero,
            RoomVacancyTimeout = Vacancy,
        });
        await app.InitializeAsync(CancellationToken.None);
    }

    private TvManager CreateApp(TvConfig config) => new(
        new Entities(_context.HaContext),
        _logger,
        _context.Scheduler,
        new CommandSequencer(TimeProvider.System),
        new FakeAppConfig<TvConfig>(config));

    private void VerifyCalled(string domain, string service, string entityId) =>
        _context.HaContext.Received(1).CallService(
            domain,
            service,
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Single() == entityId),
            Arg.Any<object?>());

    private static EntityState RemoteState(string activity) => new()
    {
        EntityId = "remote.tvrummet",
        State = HomeAssistantStates.On,
        AttributesJson = JsonSerializer.SerializeToElement(new { current_activity = activity }),
    };
}
