using FluentAssertions;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging;
using NetDaemon.HassModel;
using NetDaemon.HassModel.Entities;
using NetDaemonApps.Tests.Helpers;
using NSubstitute;
using System.Linq;
using System.Reactive.Linq;
using System.Text.Json;

namespace NetDaemonApps.Tests;

public sealed class TomasOfficeAppTests
{
    private const string Room = "binary_sensor.tomas_rum_eprl_occupancy";
    private const string Desk = "binary_sensor.tomas_rum_eprl_zone_1_occupancy";
    private const string DeskLight = "light.tomas_rum_led_skrivbord";
    private const string KeyLight = "light.elgato_key_light";

    private readonly AppTestContext _context = AppTestContext.New();
    private readonly ITriggerManager _triggerManager = Substitute.For<ITriggerManager>();
    private readonly ILogger<TomasOfficeApp> _logger = Substitute.For<ILogger<TomasOfficeApp>>();

    public TomasOfficeAppTests()
    {
        _triggerManager.RegisterTrigger(Arg.Any<object>()).Returns(Observable.Never<JsonElement>());
    }

    [Fact]
    public async Task DeskLight_ShouldUseAtDeskColor_WhenDeskZoneBecomesOccupied()
    {
        await StartAsync();
        _context.WithEntityState(Room, "on");

        _context.ChangeStateFor(Desk).FromState("off").ToState("on");

        VerifyDeskLightColor(DeskSceneColors.AtDesk);
    }

    [Fact]
    public async Task DeskLight_ShouldUseNotAtDeskColor_WhenOnlyTheRoomIsOccupied()
    {
        await StartAsync();
        _context.WithEntityState(Desk, "off");

        _context.ChangeStateFor(Room).FromState("off").ToState("on");

        VerifyDeskLightColor(DeskSceneColors.NotAtDesk);
    }

    [Fact]
    public async Task DeskLight_ShouldTurnOff_WhenRoomAndDeskAreEmpty()
    {
        await StartAsync();
        _context.WithEntityState(Desk, "off");

        _context.ChangeStateFor(Room).FromState("on").ToState("off");

        _context.HaContext.Received(1).CallService(
            "light",
            "turn_off",
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Single() == DeskLight),
            Arg.Any<object?>());
    }

    [Fact]
    public async Task DeskLight_ShouldStayOn_WhenLeavingTheDeskButStayingInTheRoom()
    {
        await StartAsync();
        _context.WithEntityState(Room, "on");

        _context.ChangeStateFor(Desk).FromState("on").ToState("off");

        _context.HaContext.DidNotReceive().CallService(
            "light",
            "turn_off",
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Single() == DeskLight),
            Arg.Any<object?>());
        VerifyDeskLightColor(DeskSceneColors.NotAtDesk);
    }

    [Fact]
    public async Task KeyLight_ShouldTurnOn_WhenDeskZoneBecomesOccupied()
    {
        await StartAsync();
        _context.WithEntityState(KeyLight, "off");

        _context.ChangeStateFor(Desk).FromState("off").ToState("on");

        _context.HaContext.Received(1).CallService(
            "light",
            "turn_on",
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Single() == KeyLight),
            Arg.Any<object?>());
    }

    [Fact]
    public async Task KeyLight_ShouldStayOff_WhenOnlyTheRoomIsOccupied()
    {
        await StartAsync();
        _context.WithEntityState(KeyLight, "off");

        _context.ChangeStateFor(Room).FromState("off").ToState("on");

        _context.HaContext.DidNotReceive().CallService(
            "light",
            "turn_on",
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Single() == KeyLight),
            Arg.Any<object?>());
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenDeskOccupancyIsMissing()
    {
        var config = new TomasOfficeConfig { RoomOccupancy = new BinarySensorEntity(_context.HaContext, Room) };

        var act = () => CreateApp(config);

        act.Should().Throw<ArgumentNullException>().WithParameterName("_config.DeskOccupancy");
    }

    private async Task StartAsync()
    {
        var app = CreateApp(new TomasOfficeConfig
        {
            RoomOccupancy = new BinarySensorEntity(_context.HaContext, Room),
            DeskOccupancy = new BinarySensorEntity(_context.HaContext, Desk),
        });
        await app.InitializeAsync(CancellationToken.None);
    }

    private TomasOfficeApp CreateApp(TomasOfficeConfig config) => new(
        new Entities(_context.HaContext),
        _triggerManager,
        _context.Scheduler,
        _logger,
        new FakeAppConfig<TomasOfficeConfig>(config));

    private void VerifyDeskLightColor(IReadOnlyList<int> color) =>
        _context.HaContext.Received(1).CallService(
            "light",
            "turn_on",
            Arg.Is<ServiceTarget>(target => target.EntityIds!.Single() == DeskLight),
            Arg.Is<object?>(data => HasRgbColor(data, color)));

    private static bool HasRgbColor(object? data, IReadOnlyList<int> color) =>
        data is LightTurnOnParameters { RgbColor: { } rgb } && rgb.SequenceEqual(color);
}
