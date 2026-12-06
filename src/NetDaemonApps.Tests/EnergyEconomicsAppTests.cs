using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using HomeAssistantGenerated;
using Microsoft.Extensions.Logging;
using NetDaemon.Client;
using NetDaemon.Client.HomeAssistant.Model;
using NetDaemon.HassModel.Entities;
using NetDaemonApps.Tests.Helpers;
using NSubstitute;

namespace NetDaemonApps.Tests;

public sealed class EnergyEconomicsAppTests : IDisposable
{
    private static readonly DateTimeOffset DayStart = new(2026, 11, 24, 0, 0, 0, TimeSpan.FromHours(1));
    private const string Prefix = "sensor.solis_inverter_ballstavagen_78_";
    private const string SensorPath = "states/sensor.energiekonomi";
    private static readonly ElectricityTariff Tariff = new EnergyEconomicsConfig().Tariff;
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"energy-economics-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public async Task InitializeAsync_ShouldPriceEnergyInTheQuarterItMoved_WhenThePowerProfileShowsIt()
    {
        var fixture = new Fixture(this, DayStart.AddHours(10).AddMinutes(5));
        fixture.SetCounters(home: 1.1m, import: 3.3m, charge: 2.2m);
        // The battery charged from the grid in quarter 8, the house ran in quarter 20.
        fixture.FiveMinutePower(DayStart.AddHours(2), 3, grid: -8000, battery: 8000);
        fixture.FiveMinutePower(DayStart.AddHours(5), 3, grid: -4000, home: 4000);
        using var app = fixture.CreateApp();

        await app.InitializeAsync(CancellationToken.None);

        var day = fixture.Day("2026-11-24");
        day.GetProperty("battery").GetDecimal().Should().Be(Round(-2.2m * Tariff.BuyPrice(Fixture.Spot(8))));
        day.GetProperty("actual").GetDecimal().Should()
            .Be(Round(2.2m * Tariff.BuyPrice(Fixture.Spot(8)) + 1.1m * Tariff.BuyPrice(Fixture.Spot(20))));
        day.GetProperty("without").GetDecimal().Should().Be(Round(1.1m * Tariff.BuyPrice(Fixture.Spot(20))));
        day.GetProperty("charge_spot").GetDecimal().Should().Be(Round(2.2m * Fixture.Spot(8)));
        fixture.Attributes.GetProperty("spot_now").GetDecimal().Should().Be(Fixture.Spot(40));
    }

    [Fact]
    public async Task InitializeAsync_ShouldWaitForCounters_WhenTheInverterIsUnavailable()
    {
        var fixture = new Fixture(this, DayStart.AddHours(10));
        fixture.Context.WithEntityState($"{Prefix}grid_import_today", "unavailable");
        using var app = fixture.CreateApp();
        await app.InitializeAsync(CancellationToken.None);

        fixture.Attributes.GetProperty("days").EnumerateArray().Should().BeEmpty();

        fixture.SetCounters(home: 2, import: 2);
        fixture.Context.AdvanceTimeBy(TimeSpan.FromMinutes(15).Ticks);

        fixture.PublishedStates.Should().HaveCount(2);
        fixture.Day("2026-11-24").GetProperty("without").GetDecimal().Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task InitializeAsync_ShouldSettlePastDays_AndRecalculateOnlyTheOpenDay()
    {
        var fixture = new Fixture(this, DayStart.AddHours(10).AddMinutes(5), backfillFrom: new DateOnly(2026, 11, 23));
        var yesterday = DayStart.AddDays(-1);
        fixture.HourlyPower(yesterday.AddHours(3), home: 2000, grid: -2000);
        fixture.HourlyCounter("grid_import_total", yesterday, Enumerable.Repeat(0m, 3).Append(2).Concat(Enumerable.Repeat(0m, 20)));
        fixture.HourlyCounter("home_load_total", yesterday, Enumerable.Repeat(0m, 3).Append(2).Concat(Enumerable.Repeat(0m, 20)));
        fixture.SetCounters(home: 1, import: 1);
        using var app = fixture.CreateApp();

        await app.InitializeAsync(CancellationToken.None);
        fixture.Context.AdvanceTimeBy(TimeSpan.FromMinutes(15).Ticks);

        // Hour 3 of the day costs the average of quarters 12 to 15.
        var hourThree = Enumerable.Range(12, 4).Average(index => Tariff.BuyPrice(Fixture.Spot(index)));
        fixture.Day("2026-11-23").GetProperty("actual").GetDecimal().Should().Be(Round(2 * hourThree));
        fixture.StatisticsStarts().Should().Equal(
            Enumerable.Repeat("2026-11-22T23:00:00.0000000Z", 3).Concat(Enumerable.Repeat("2026-11-23T23:00:00.0000000Z", 3)));
    }

    [Fact]
    public async Task InitializeAsync_ShouldPreferTheDailyCounters_WhenTheRecorderKeptEveryHour()
    {
        var fixture = new Fixture(this, DayStart.AddHours(10), backfillFrom: new DateOnly(2026, 11, 23));
        var yesterday = DayStart.AddDays(-1);
        fixture.HourlyCounter("grid_import_today", yesterday, Enumerable.Repeat(0.1m, 24));
        fixture.HourlyCounter("grid_import_total", yesterday, Enumerable.Repeat(0m, 23).Append(3));
        fixture.HourlyCounter("home_load_today", yesterday.AddHours(1), Enumerable.Repeat(0.1m, 23));
        fixture.HourlyCounter("home_load_total", yesterday, Enumerable.Repeat(0m, 23).Append(2));
        using var app = fixture.CreateApp();

        await app.InitializeAsync(CancellationToken.None);

        var day = fixture.Day("2026-11-23");
        var average = Enumerable.Range(0, 96).Average(index => Tariff.BuyPrice(Fixture.Spot(index)));
        day.GetProperty("actual").GetDecimal().Should().Be(Round(2.4m * average));
        day.GetProperty("without").GetDecimal().Should().Be(Round(2 * average));
    }

    [Fact]
    public async Task InitializeAsync_ShouldRecalculate_WhenTheLedgerWasWrittenByAnOlderModel()
    {
        var fixture = new Fixture(this, DayStart.AddHours(10), backfillFrom: new DateOnly(2026, 11, 24));
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(fixture.LedgerPath,
            """{"version":2,"ledger":{"recent":[],"days":[{"date":"2026-11-23","economics":{"solarSavings":5}}]},"sample":null}""");
        using var app = fixture.CreateApp();

        await app.InitializeAsync(CancellationToken.None);

        File.Exists(fixture.LedgerPath + ".v2").Should().BeTrue();
        var saved = File.ReadAllText(fixture.LedgerPath);
        saved.Should().Contain("\"version\":3").And.NotContain("2026-11-23");
    }

    [Fact]
    public async Task InitializeAsync_ShouldStartOver_WhenTheLedgerIsUnreadable()
    {
        var fixture = new Fixture(this, DayStart.AddHours(10));
        Directory.CreateDirectory(_directory);
        await File.WriteAllTextAsync(fixture.LedgerPath, "{ not json");
        using var app = fixture.CreateApp();

        await app.InitializeAsync(CancellationToken.None);

        Directory.GetFiles(_directory, "*.unreadable").Should().ContainSingle();
        fixture.PublishedStates.Should().ContainSingle();
        File.ReadAllText(fixture.LedgerPath).Should().Contain("\"version\":3");
    }

    private static decimal Round(decimal value) => Math.Round(value, 2);

    private sealed class Fixture
    {
        private readonly IHomeAssistantRunner _runner = Substitute.For<IHomeAssistantRunner>();
        private readonly DateOnly? _backfillFrom;
        private readonly Dictionary<string, Dictionary<string, List<(DateTimeOffset Start, decimal Value)>>> _statistics = new()
        {
            ["5minute"] = [],
            ["hour"] = [],
        };

        public Fixture(EnergyEconomicsAppTests test, DateTimeOffset now, DateOnly? backfillFrom = null)
        {
            _backfillFrom = backfillFrom;
            LedgerPath = Path.Combine(test._directory, "energiekonomi.json");
            Context = AppTestContext.New(now.UtcDateTime);
            SetCounters();

            var connection = Substitute.For<IHomeAssistantConnection>();
            connection.SendCommandAndReturnResponseRawAsync<CommandMessage>(Arg.Any<CommandMessage>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var command = call.Arg<CommandMessage>();
                    Commands.Add(command);
                    return command.Type == "recorder/statistics_during_period"
                        ? Statistics(JsonElement.Parse(command.GetJsonString()))
                        : JsonSerializer.SerializeToElement(new { platform = "nordpool", config_entry_id = "my-nordpool-entry" });
                });
            connection.PostApiCallAsync<JsonElement?>(SensorPath, Arg.Any<CancellationToken>(),
                    Arg.Do<object?>(value => PublishedStates.Add(JsonSerializer.SerializeToElement(value))))
                .Returns(JsonSerializer.SerializeToElement(new { entity_id = "sensor.energiekonomi" }));
            _runner.CurrentConnection.Returns(connection);

            Context.HaContext.CallServiceWithResponseAsync(
                    "nordpool", "get_prices_for_date", Arg.Any<ServiceTarget?>(), Arg.Any<NordpoolGetPricesForDateParameters>())
                .Returns(call => PriceResponse(call.Arg<NordpoolGetPricesForDateParameters>().Date!.Value));
        }

        public AppTestContext Context { get; }
        public string LedgerPath { get; }
        public List<JsonElement> PublishedStates { get; } = [];
        public List<CommandMessage> Commands { get; } = [];
        public JsonElement Attributes => PublishedStates[^1].GetProperty("attributes");

        // Quarter n of the day costs (100 + n) SEK/MWh.
        public static decimal Spot(int quarter) => (100m + quarter) / 1000m;

        public JsonElement Day(string date) =>
            Attributes.GetProperty("days").EnumerateArray().Single(day => day.GetProperty("date").GetString() == date);

        public IEnumerable<string> StatisticsStarts() => Commands
            .Where(command => command.Type == "recorder/statistics_during_period")
            .Select(command => JsonElement.Parse(command.GetJsonString()).GetProperty("start_time").GetString()!);

        public void SetCounters(decimal solar = 0, decimal home = 0, decimal import = 0, decimal charge = 0)
        {
            Context.WithEntityState($"{Prefix}inverter_generation_today", solar);
            Context.WithEntityState($"{Prefix}home_load_today", home);
            Context.WithEntityState($"{Prefix}grid_import_today", import);
            Context.WithEntityState($"{Prefix}grid_export_today", 0m);
            Context.WithEntityState($"{Prefix}battery_charge_today", charge);
            Context.WithEntityState($"{Prefix}battery_discharge_today", 0m);
        }

        public void FiveMinutePower(DateTimeOffset start, int slots, decimal home = 0, decimal grid = 0, decimal battery = 0)
        {
            for (var slot = 0; slot < slots; slot++)
            {
                Power("5minute", start.AddMinutes(5 * slot), home, grid, battery);
            }
        }

        public void HourlyPower(DateTimeOffset start, decimal home = 0, decimal grid = 0, decimal battery = 0) =>
            Power("hour", start, home, grid, battery);

        public void HourlyCounter(string counter, DateTimeOffset start, IEnumerable<decimal> changes)
        {
            foreach (var (change, index) in changes.Select((change, index) => (change, index)))
            {
                Add("hour", Prefix + counter, start.AddHours(index), change);
            }
        }

        public EnergyEconomicsApp CreateApp() => new(
            new Entities(Context.HaContext), new NordpoolServices(Context.HaContext), _runner, Context.Scheduler,
            Substitute.For<ILogger<EnergyEconomicsApp>>(),
            new FakeAppConfig<EnergyEconomicsConfig>(new EnergyEconomicsConfig { LedgerPath = LedgerPath, BackfillFrom = _backfillFrom }));

        private void Power(string period, DateTimeOffset start, decimal home, decimal grid, decimal battery)
        {
            Add(period, Prefix + "home_load_power", start, home);
            Add(period, Prefix + "grid_active_power", start, grid);
            Add(period, Prefix + "battery_power", start, battery);
        }

        private void Add(string period, string id, DateTimeOffset start, decimal value)
        {
            var points = _statistics[period].TryGetValue(id, out var existing) ? existing : _statistics[period][id] = [];
            points.Add((start, value));
        }

        private JsonElement Statistics(JsonElement command)
        {
            var period = command.GetProperty("period").GetString()!;
            var type = command.GetProperty("types")[0].GetString()!;
            var start = command.GetProperty("start_time").GetDateTimeOffset();
            var end = command.GetProperty("end_time").GetDateTimeOffset();
            var result = new Dictionary<string, object[]>();
            foreach (var id in command.GetProperty("statistic_ids").EnumerateArray().Select(id => id.GetString()!))
            {
                if (_statistics[period].TryGetValue(id, out var points))
                {
                    result[id] = points.Where(point => point.Start >= start && point.Start < end)
                        .Select(point => (object)new Dictionary<string, object>
                        {
                            ["start"] = point.Start.ToUnixTimeMilliseconds(),
                            [type] = point.Value,
                        })
                        .ToArray();
                }
            }

            return JsonSerializer.SerializeToElement(result);
        }

        private static JsonElement PriceResponse(DateOnly date)
        {
            var start = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(1));
            return JsonSerializer.SerializeToElement(new
            {
                SE2 = Enumerable.Range(0, 96).Select(index => new
                {
                    start = start.AddMinutes(15 * index).ToUniversalTime(),
                    end = start.AddMinutes(15 * (index + 1)).ToUniversalTime(),
                    price = 100m + index,
                }),
            });
        }
    }
}
