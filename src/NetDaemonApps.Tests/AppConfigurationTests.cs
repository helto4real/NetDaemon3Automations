using System.IO;
using System.Linq;
using System.Reactive.Concurrency;
using FluentAssertions;
using HomeAssistantGenerated;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Reactive.Testing;
using NetDaemon.AppModel;
using NetDaemon.Client;
using NetDaemon.Extensions.Scheduler;
using NetDaemon.Extensions.Tts;
using NetDaemon.HassModel;
using NSubstitute;

namespace NetDaemonApps.Tests;

public sealed class AppConfigurationTests
{
    [Theory]
    [InlineData(typeof(PrinterConfig))]
    [InlineData(typeof(CalendarAnnouncementConfig))]
    [InlineData(typeof(ChristmasLightsConfiguration))]
    [InlineData(typeof(ElectricityPriceTipsConfig))]
    [InlineData(typeof(EnergyEconomicsConfig))]
    [InlineData(typeof(EventStreamWatchdogConfig))]
    [InlineData(typeof(GlobalConfig))]
    [InlineData(typeof(LightsConfiguration))]
    [InlineData(typeof(SpotifyConfig))]
    [InlineData(typeof(TvConfig))]
    [InlineData(typeof(WelcomeConfig))]
    [InlineData(typeof(ElinsOfficeConfig))]
    [InlineData(typeof(TomasOfficeConfig))]
    public void Configuration_ShouldExistUnderFullTypeName_WhenPublishedYamlIsLoaded(Type configType)
    {
        using var configuration = LoadConfiguration();

        configuration.GetSection(configType.FullName!).Exists().Should().BeTrue();
    }

    [Fact]
    public void Configuration_ShouldBindRequiredEntities_WhenResolvedThroughNetDaemon()
    {
        using var configuration = LoadConfiguration();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(Substitute.For<IHaContext>())
            .AddNetDaemonAppModel()
            .AddHomeAssistantGenerated()
            .BuildServiceProvider();
        using var scope = services.CreateScope();

        var lights = scope.ServiceProvider.GetRequiredService<IAppConfig<LightsConfiguration>>().Value;
        var welcome = scope.ServiceProvider.GetRequiredService<IAppConfig<WelcomeConfig>>().Value;
        var office = scope.ServiceProvider.GetRequiredService<IAppConfig<TomasOfficeConfig>>().Value;
        var tv = scope.ServiceProvider.GetRequiredService<IAppConfig<TvConfig>>().Value;
        var electricity = scope.ServiceProvider.GetRequiredService<IAppConfig<ElectricityPriceTipsConfig>>().Value;

        lights.LivingRoomPirs.Should().HaveCount(2);
        lights.TvRoomPirs.Should().HaveCount(3);
        lights.KitchenPir.EntityId.Should().Be("binary_sensor.kok_pir_occupancy");
        welcome.HallwayMediaPlayer.EntityId.Should().Be("media_player.vardagsrum");
        welcome.DoorSensor.EntityId.Should().Be("binary_sensor.hall_dorr_sensor_contact");
        welcome.Greetings.Should().HaveCount(20);
        office.BlindsMqttDevice.Should().Be("tomas_rum_knapp_rullgardin");
        office.RoomOccupancy.EntityId.Should().Be("binary_sensor.tomas_rum_eprl_occupancy");
        office.DeskOccupancy.EntityId.Should().Be("binary_sensor.tomas_rum_eprl_zone_1_occupancy");
        tv.SofaOccupancy.EntityId.Should().Be("binary_sensor.tvrumm_eprl_occupancy");
        electricity.MinimumWindow.Should().Be(TimeSpan.FromHours(2));
        electricity.LowPriceSekPerKwh.Should().Be(0.30m);
    }

    [Fact]
    public void EnergyEconomicsConfig_ShouldBindInvoiceTariff_WhenResolvedThroughNetDaemon()
    {
        using var configuration = LoadConfiguration();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddNetDaemonAppModel()
            .BuildServiceProvider();
        using var scope = services.CreateScope();

        var economy = scope.ServiceProvider.GetRequiredService<IAppConfig<EnergyEconomicsConfig>>().Value;

        economy.Tariff.BuyPrice(0.365m).Should().Be(1.310625m);
        economy.BackfillFrom.Should().Be(new DateOnly(2026, 11, 2));
        economy.GridMetering.Should().Be(GridMetering.PhaseSummed);
        economy.LedgerPath.Should().Be("/config/netdaemon-energy/energiekonomi.json");
    }

    [Fact]
    public void EnergyEconomicsApp_ShouldActivate_WithNetDaemonRegistrations()
    {
        using var configuration = LoadConfiguration();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(Substitute.For<IHaContext>())
            .AddSingleton(Substitute.For<IHomeAssistantRunner>())
            .AddSingleton<IScheduler>(new TestScheduler())
            .AddNetDaemonAppModel()
            .AddHomeAssistantGenerated()
            .BuildServiceProvider();
        using var scope = services.CreateScope();

        using var app = ActivatorUtilities.CreateInstance<EnergyEconomicsApp>(scope.ServiceProvider);
    }

    [Fact]
    public void EnergyEconomicsConfig_ShouldFailClearly_WhenLedgerPathIsRelative()
    {
        var config = new EnergyEconomicsConfig { LedgerPath = "energiekonomi.json" };

        config.Invoking(value => value.Validate()).Should().Throw<ArgumentException>().WithParameterName("LedgerPath");
    }

    [Fact]
    public void ElectricityPriceTipsApp_ShouldActivate_WithNetDaemonRegistrations()
    {
        using var configuration = LoadConfiguration();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(Substitute.For<IHaContext>())
            .AddSingleton(Substitute.For<IHomeAssistantRunner>())
            .AddSingleton(Substitute.For<ITextToSpeechService>())
            .AddSingleton<IScheduler>(new TestScheduler())
            .AddNetDaemonAppModel()
            .AddHomeAssistantGenerated()
            .BuildServiceProvider();
        using var scope = services.CreateScope();

        using var app = ActivatorUtilities.CreateInstance<ElectricityPriceTipsApp>(scope.ServiceProvider);
    }

    [Fact]
    public void ChristmasLightManager_ShouldActivate_WithNetDaemonRegistrations()
    {
        using var configuration = LoadConfiguration();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration)
            .AddSingleton(Substitute.For<IHaContext>())
            .AddSingleton(Substitute.For<IHaRegistry>())
            .AddSingleton(Substitute.For<INetDaemonScheduler>())
            .AddSingleton(TimeProvider.System)
            .AddNetDaemonAppModel()
            .AddHomeAssistantGenerated()
            .AddChristmasLights()
            .BuildServiceProvider();
        using var scope = services.CreateScope();

        var christmas = scope.ServiceProvider.GetRequiredService<IAppConfig<ChristmasLightsConfiguration>>().Value;
        christmas.SeasonSwitch.EntityId.Should().Be("input_boolean.julsasong");
        christmas.Label.Should().Be("julbelysning");
        christmas.RoomGroups.Select(group => group.EntityId).Should().Contain("light.tvrummet");

        using var app = ActivatorUtilities.CreateInstance<ChristmasLightManager>(scope.ServiceProvider);
    }

    private static ConfigurationManager LoadConfiguration()
    {
        var configuration = new ConfigurationManager();
        configuration.AddYamlAppConfig(Path.Combine(AppContext.BaseDirectory, "apps"));
        return configuration;
    }
}
