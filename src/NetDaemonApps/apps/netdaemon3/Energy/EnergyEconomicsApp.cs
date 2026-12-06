using System.Globalization;
using System.IO;
using System.Reactive;
using System.Reactive.Concurrency;
using System.Reactive.Disposables;
using System.Reactive.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetDaemon.Client;
using NetDaemon.Client.HomeAssistant.Model;

namespace NetDaemonApps;

/// <summary>
/// Prices the house's energy flows quarter by quarter with the SE2 spot price and the E.ON tariff,
/// and publishes what solar and the battery saved compared with a house without them. The
/// inverter's counters say how much energy moved during a day, and Home Assistant's five-minute
/// power statistics say in which quarter it moved.
/// </summary>
[NetDaemonApp]
public sealed class EnergyEconomicsApp : ReactiveApp, IAsyncInitializable
{
    internal const string EconomySensor = "sensor.energiekonomi";
    // Version 3 prices every quarter from the power profile instead of sampling the counters.
    private const int FileVersion = 3;
    private const int PublishedDays = 62;
    private const int PublishedMonths = 24;
    private static readonly TimeZoneInfo MarketTimeZone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Stockholm");
    private static readonly TimeSpan Quarter = ElectricityPricePolicy.Quarter;
    private static readonly TimeSpan FiveMinutes = TimeSpan.FromMinutes(5);
    // The counters still show yesterday until the inverter resets them shortly after midnight.
    private static readonly TimeSpan CounterResetDelay = TimeSpan.FromMinutes(30);
    // A day is final once Home Assistant has compiled the statistics for its last hour.
    private static readonly TimeSpan SettleDelay = TimeSpan.FromHours(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions FileJson = new(JsonSerializerDefaults.Web);

    private readonly Entities _entities;
    private readonly NordpoolServices _pricesService;
    private readonly IHomeAssistantRunner _homeAssistant;
    private readonly IScheduler _scheduler;
    private readonly ILogger<EnergyEconomicsApp> _logger;
    private readonly EnergyEconomicsConfig _config;
    private readonly ElectricityTariff _tariff;
    private readonly Dictionary<DateOnly, IReadOnlyList<ElectricityPriceInterval>> _prices = [];
    private string? _configEntry;
    private EnergyLedger _ledger = new();
    private bool _loaded;

    public EnergyEconomicsApp(
        Entities entities,
        NordpoolServices pricesService,
        IHomeAssistantRunner homeAssistant,
        IScheduler scheduler,
        ILogger<EnergyEconomicsApp> logger,
        IAppConfig<EnergyEconomicsConfig> config)
    {
        _entities = entities;
        _pricesService = pricesService;
        _homeAssistant = homeAssistant;
        _scheduler = scheduler;
        _logger = logger;
        _config = config.Value;
        _config.Validate();
        _tariff = _config.Tariff;
    }

    private Counter[] Counters
    {
        get
        {
            var sensors = _entities.Sensor;
            return
            [
                new(sensors.SolisInverterBallstavagen78InverterGenerationToday, sensors.SolisInverterBallstavagen78InverterGenerationTotal.EntityId,
                    (flows, kwh) => flows with { Solar = kwh }),
                new(sensors.SolisInverterBallstavagen78HomeLoadToday, sensors.SolisInverterBallstavagen78HomeLoadTotal.EntityId,
                    (flows, kwh) => flows with { Home = kwh }),
                new(sensors.SolisInverterBallstavagen78GridImportToday, sensors.SolisInverterBallstavagen78GridImportTotal.EntityId,
                    (flows, kwh) => flows with { Import = kwh }),
                new(sensors.SolisInverterBallstavagen78GridExportToday, sensors.SolisInverterBallstavagen78GridExportTotal.EntityId,
                    (flows, kwh) => flows with { Export = kwh }),
                new(sensors.SolisInverterBallstavagen78BatteryChargeToday, sensors.SolisInverterBallstavagen78BatteryChargeTotal.EntityId,
                    (flows, kwh) => flows with { Charge = kwh }),
                new(sensors.SolisInverterBallstavagen78BatteryDischargeToday, sensors.SolisInverterBallstavagen78BatteryDischargeTotal.EntityId,
                    (flows, kwh) => flows with { Discharge = kwh }),
            ];
        }
    }

    private string[] PowerSensors
    {
        get
        {
            var sensors = _entities.Sensor;
            return
            [
                sensors.SolisInverterBallstavagen78PvString1Power.EntityId,
                sensors.SolisInverterBallstavagen78PvString2Power.EntityId,
                sensors.SolisInverterBallstavagen78HomeLoadPower.EntityId,
                sensors.SolisInverterBallstavagen78GridActivePower.EntityId,
                sensors.SolisInverterBallstavagen78BatteryPower.EntityId,
            ];
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => InitializeOnce(() =>
    {
        var lifetime = Track(new CancellationDisposable());
        var ticks = Observable.Timer(QuarterStart(_scheduler.Now) + Quarter, Quarter, _scheduler).Select(_ => Unit.Default);
        SubscribeLoggedAsync(ticks.StartWith(Unit.Default), _logger, "evaluate energy economics",
            _ => EvaluateAsync(lifetime.Token));
    }, cancellationToken);

    private async Task EvaluateAsync(CancellationToken cancellationToken)
    {
        if (!_loaded)
        {
            Load();
            _loaded = true;
        }

        var now = WholeSecond(_scheduler.Now);
        var today = LocalDate(now);
        var first = _ledger.SettledThrough?.AddDays(1) ?? _config.BackfillFrom ?? today;
        if (first > today)
        {
            first = today;
        }

        var statistics = await ReadStatisticsAsync(MarketTime(first), now, cancellationToken).ConfigureAwait(false);
        var settling = true;
        for (var day = first; day <= today; day = day.AddDays(1))
        {
            var priced = await PriceDayAsync(day, now, statistics, cancellationToken).ConfigureAwait(false);
            settling &= priced && now >= MarketTime(day.AddDays(1)) + SettleDelay;
            if (settling)
            {
                _ledger.Settle(day);
            }
        }

        Save();
        await PublishAsync(now, cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> PriceDayAsync(DateOnly day, DateTimeOffset now, Statistics statistics, CancellationToken cancellationToken)
    {
        var start = MarketTime(day);
        var end = MarketTime(day.AddDays(1));
        var isToday = now < end;
        if (isToday && now < start + CounterResetDelay)
        {
            return false;
        }

        if ((isToday ? ReadCounters() : statistics.Counted(day, start, end, Counters)) is not { } measured)
        {
            _logger.LogDebug("No energy counters for {Date}; the day is priced later.", day);
            return false;
        }

        if (await PricesAsync(day, cancellationToken).ConfigureAwait(false) is not { } prices)
        {
            return false;
        }

        var spot = prices.ToDictionary(price => price.Start, price => price.Price);
        var quarterStarts = new List<DateTimeOffset>();
        for (var quarter = start; quarter < end && quarter < now; quarter += Quarter)
        {
            quarterStarts.Add(quarter);
        }

        if (quarterStarts.Any(quarter => !spot.ContainsKey(quarter)))
        {
            _logger.LogWarning("SE2 prices for {Date} do not cover every quarter; the day is priced later.", day);
            return false;
        }

        var shape = EnergyProfilePolicy.Shape(quarterStarts, Quarter, statistics.Power(start, end));
        var flows = EnergyProfilePolicy.Distribute(shape, measured, _config.GridMetering);
        var quarters = quarterStarts
            .Select((quarter, index) => new EnergyPeriod(quarter, quarter + Quarter,
                EnergyEconomicsPolicy.Evaluate(flows[index], spot[quarter], _tariff)))
            .ToArray();
        _ledger.ReplaceDay(day, start, end, quarters);
        return true;
    }

    private EnergyFlows? ReadCounters()
    {
        var flows = default(EnergyFlows);
        foreach (var counter in Counters)
        {
            if (counter.Today.State is not { } reading || !double.IsFinite(reading) || reading < 0)
            {
                return null;
            }

            flows = counter.Set(flows, (decimal)reading);
        }

        return flows;
    }

    private async Task<Statistics> ReadStatisticsAsync(DateTimeOffset start, DateTimeOffset end, CancellationToken cancellationToken)
    {
        var counterIds = Counters.SelectMany(counter => new[] { counter.Today.EntityId, counter.TotalId }).ToArray();
        var fiveMinutes = await ReadAsync(PowerSensors, "5minute", "mean").ConfigureAwait(false);
        var hours = await ReadAsync(PowerSensors, "hour", "mean").ConfigureAwait(false);
        var counters = await ReadAsync(counterIds, "hour", "change").ConfigureAwait(false);
        return new Statistics(PowerSensors, fiveMinutes, hours, counters);

        async Task<JsonElement> ReadAsync(string[] ids, string period, string type)
        {
            var command = new StatisticsDuringPeriod
            {
                Type = "recorder/statistics_during_period",
                StartTime = start.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                EndTime = end.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
                StatisticIds = ids,
                Period = period,
                Types = [type],
            };
            using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            request.CancelAfter(RequestTimeout);
            var response = await GetConnection().SendCommandAndReturnResponseRawAsync<CommandMessage>(command, request.Token)
                .ConfigureAwait(false);
            return response is { ValueKind: JsonValueKind.Object } statistics
                ? statistics
                : throw new InvalidDataException($"Home Assistant returned no {period} statistics.");
        }
    }

    private static DateTimeOffset ReadTime(JsonElement value) => value.ValueKind == JsonValueKind.Number
        ? DateTimeOffset.FromUnixTimeMilliseconds((long)value.GetDouble())
        : value.GetDateTimeOffset();

    private async Task<IReadOnlyList<ElectricityPriceInterval>?> PricesAsync(DateOnly day, CancellationToken cancellationToken)
    {
        if (_prices.TryGetValue(day, out var cached))
        {
            return cached;
        }

        try
        {
            _configEntry ??= await NordPoolPrices.GetConfigEntryAsync(
                GetConnection(), _entities.Sensor.NordPoolSe2AktuelltPris.EntityId, cancellationToken).ConfigureAwait(false);
            var prices = await NordPoolPrices.ReadDayAsync(
                _pricesService, _configEntry, day, MarketTime(day), MarketTime(day.AddDays(1)), cancellationToken)
                .ConfigureAwait(false);
            var today = LocalDate(_scheduler.Now);
            foreach (var expired in _prices.Keys.Where(date => date < today.AddDays(-2)).ToArray())
            {
                _prices.Remove(expired);
            }

            _prices[day] = prices;
            return prices;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(exception, "Could not load SE2 prices for {Date}; energy is priced later.", day);
            return null;
        }
    }

    private async Task PublishAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var today = LocalDate(now);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var month = _ledger.Months(monthStart, today).SingleOrDefault()?.Economics ?? default;
        var quarter = (await PricesAsync(today, cancellationToken).ConfigureAwait(false))?
            .FirstOrDefault(price => price.Start <= now && now < price.End);
        decimal? spot = quarter is { } current ? current.Price : null;
        var days = _ledger.Days(today.AddDays(1 - PublishedDays), today);

        using var request = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        request.CancelAfter(RequestTimeout);
        var result = await GetConnection().PostApiCallAsync<JsonElement?>(
            $"states/{EconomySensor}",
            request.Token,
            new
            {
                state = Math.Round(month.NetSavings, 2),
                attributes = new
                {
                    friendly_name = "Energiekonomi",
                    unit_of_measurement = "SEK",
                    device_class = "monetary",
                    icon = "mdi:piggy-bank-outline",
                    updated = ToLocal(now),
                    recorded_from = days.Count > 0 ? days[0].Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
                    spot_now = spot,
                    buy_price_now = spot is { } buySpot ? Math.Round(_tariff.BuyPrice(buySpot), 4) : (decimal?)null,
                    sell_price_now = spot is { } sellSpot ? Math.Round(_tariff.SellPrice(sellSpot), 4) : (decimal?)null,
                    tariff = new
                    {
                        supplier_variable_costs_ore = _config.SupplierVariableCostsOrePerKwh,
                        supplier_markup_ore = _config.SupplierMarkupOrePerKwh,
                        grid_transfer_ore = _config.GridTransferOrePerKwh,
                        energy_tax_ore = _config.EnergyTaxOrePerKwh,
                        vat_rate = _config.VatRate,
                        sell_addition_ore = _config.SellMarkupOrePerKwh + _config.GridBenefitOrePerKwh,
                    },
                    last_24h = Describe(_ledger.Last(TimeSpan.FromDays(1), now)),
                    days = days.Select(day => Describe(day.Economics, ("date", day.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).ToArray(),
                    months = _ledger.Months(monthStart.AddMonths(1 - PublishedMonths), today)
                        .Select(entry => Describe(entry.Economics, ("month", $"{entry.Year:D4}-{entry.Month:D2}"))).ToArray(),
                },
            }).ConfigureAwait(false);

        if (result is null)
        {
            throw new InvalidOperationException($"Home Assistant did not confirm the state of {EconomySensor}.");
        }
    }

    private static Dictionary<string, object> Describe(EnergyEconomics economics, params (string Key, object Value)[] keys)
    {
        var values = new Dictionary<string, object>(keys.Length + 12);
        foreach (var (key, value) in keys)
        {
            values[key] = value;
        }

        values["net"] = Math.Round(economics.NetSavings, 2);
        values["solar"] = Math.Round(economics.SolarSavings, 2);
        values["battery"] = Math.Round(economics.BatterySavings, 2);
        values["system"] = Math.Round(economics.SystemSavings, 2);
        values["actual"] = Math.Round(economics.ActualCost, 2);
        values["without"] = Math.Round(economics.CostWithoutSystem, 2);
        values["solar_kwh"] = Math.Round(economics.SolarKwh, 2);
        values["charged_kwh"] = Math.Round(economics.ChargedKwh, 2);
        values["discharged_kwh"] = Math.Round(economics.DischargedKwh, 2);
        values["loss_kwh"] = Math.Round(economics.SystemLossKwh, 2);
        values["charge_spot"] = Math.Round(economics.ChargeSpotSek, 2);
        values["discharge_spot"] = Math.Round(economics.DischargeSpotSek, 2);
        return values;
    }

    private void Load()
    {
        if (!File.Exists(_config.LedgerPath))
        {
            return;
        }

        try
        {
            var file = JsonSerializer.Deserialize<LedgerFile>(File.ReadAllText(_config.LedgerPath), FileJson)
                ?? throw new InvalidDataException("The ledger file is empty.");
            if (file.Version != FileVersion)
            {
                var previous = $"{_config.LedgerPath}.v{file.Version}";
                File.Move(_config.LedgerPath, previous, overwrite: true);
                _logger.LogInformation("The energy ledger was written by model version {Version}; kept it as {Path} and recalculating.",
                    file.Version, previous);
                return;
            }

            _ledger = EnergyLedger.FromSnapshot(file.Ledger);
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or NotSupportedException)
        {
            var aside = $"{_config.LedgerPath}.{_scheduler.Now.UtcDateTime:yyyyMMddHHmmss}.unreadable";
            File.Move(_config.LedgerPath, aside);
            _logger.LogError(exception, "Could not read the energy ledger; moved it to {Path} and starting over.", aside);
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_config.LedgerPath)!);
        var temporary = _config.LedgerPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(new LedgerFile(FileVersion, _ledger.ToSnapshot()), FileJson));
        File.Move(temporary, _config.LedgerPath, overwrite: true);
    }

    private IHomeAssistantConnection GetConnection() => _homeAssistant.CurrentConnection
        ?? throw new InvalidOperationException("No connection to Home Assistant.");

    private static DateTimeOffset QuarterStart(DateTimeOffset time) =>
        new(time.UtcTicks - time.UtcTicks % Quarter.Ticks, TimeSpan.Zero);

    private static DateTimeOffset WholeSecond(DateTimeOffset time) =>
        new(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerSecond, TimeSpan.Zero);

    private static DateTimeOffset Max(DateTimeOffset left, DateTimeOffset right) => left > right ? left : right;

    private static DateOnly LocalDate(DateTimeOffset time) => DateOnly.FromDateTime(ToLocal(time).DateTime);

    private static DateTimeOffset MarketTime(DateOnly day)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(midnight, MarketTimeZone.GetUtcOffset(midnight));
    }

    private static DateTimeOffset ToLocal(DateTimeOffset time) => TimeZoneInfo.ConvertTime(time, MarketTimeZone);

    private sealed record LedgerFile(int Version, EnergyLedgerSnapshot Ledger);

    private sealed record Counter(NumericSensorEntity Today, string TotalId, Func<EnergyFlows, decimal, EnergyFlows> Set);

    /// <summary>Hourly counter changes and power means, as Home Assistant's recorder keeps them.</summary>
    private sealed class Statistics(string[] powerIds, JsonElement fiveMinutes, JsonElement hours, JsonElement counters)
    {
        private readonly Dictionary<string, SortedDictionary<DateTimeOffset, decimal>> _fiveMinutes = Read(fiveMinutes, "mean");
        private readonly Dictionary<string, SortedDictionary<DateTimeOffset, decimal>> _hours = Read(hours, "mean");
        private readonly Dictionary<string, SortedDictionary<DateTimeOffset, decimal>> _counters = Read(counters, "change");

        /// <summary>
        /// Sums a day's counter changes. The daily counters resolve 0.1 kWh, so they are used when the
        /// recorder kept every hour of the day; otherwise the lifetime counters fill in.
        /// </summary>
        public EnergyFlows? Counted(DateOnly day, DateTimeOffset start, DateTimeOffset end, IEnumerable<Counter> counters)
        {
            var hours = (int)Math.Round((end - start).TotalHours);
            var flows = default(EnergyFlows);
            var recorded = false;
            foreach (var counter in counters)
            {
                var today = Hours(_counters, counter.Today.EntityId, start, end);
                var total = Hours(_counters, counter.TotalId, start, end);
                var changes = today.Count == hours ? today : total;
                recorded |= changes.Count > 0;
                flows = counter.Set(flows, changes.Sum(change => Math.Max(0, change)));
            }

            // Without a single recorded hour the day is unknown, not empty.
            return recorded ? flows : null;
        }

        /// <summary>Five-minute power means, with hourly means for hours the recorder no longer keeps in detail.</summary>
        public IEnumerable<PowerSample> Power(DateTimeOffset start, DateTimeOffset end)
        {
            var detailed = Samples(_fiveMinutes, FiveMinutes, start, end).ToArray();
            var covered = detailed.Select(sample => HourStart(sample.Start)).ToHashSet();
            return detailed.Concat(Samples(_hours, TimeSpan.FromHours(1), start, end)
                .Where(sample => !covered.Contains(sample.Start)));
        }

        private IEnumerable<PowerSample> Samples(
            Dictionary<string, SortedDictionary<DateTimeOffset, decimal>> statistics, TimeSpan duration, DateTimeOffset start, DateTimeOffset end)
        {
            decimal Mean(int index, DateTimeOffset time) =>
                statistics.TryGetValue(powerIds[index], out var points) ? points.GetValueOrDefault(time) : 0;

            return powerIds.SelectMany(id => statistics.TryGetValue(id, out var points) ? points.Keys : Enumerable.Empty<DateTimeOffset>())
                .Where(time => time >= start && time < end)
                .Distinct()
                .Order()
                .Select(time => new PowerSample(time, duration,
                    SolarWatts: Mean(0, time) + Mean(1, time),
                    HomeWatts: Mean(2, time),
                    GridWatts: Mean(3, time),
                    BatteryWatts: Mean(4, time)));
        }

        private static List<decimal> Hours(
            Dictionary<string, SortedDictionary<DateTimeOffset, decimal>> statistics, string id, DateTimeOffset start, DateTimeOffset end) =>
            statistics.TryGetValue(id, out var points)
                ? points.Where(point => point.Key >= start && point.Key < end).Select(point => point.Value).ToList()
                : [];

        private static DateTimeOffset HourStart(DateTimeOffset time) =>
            new(time.UtcTicks - time.UtcTicks % TimeSpan.TicksPerHour, TimeSpan.Zero);

        private static Dictionary<string, SortedDictionary<DateTimeOffset, decimal>> Read(JsonElement response, string type)
        {
            var result = new Dictionary<string, SortedDictionary<DateTimeOffset, decimal>>();
            foreach (var statistic in response.EnumerateObject())
            {
                if (statistic.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                var points = new SortedDictionary<DateTimeOffset, decimal>();
                foreach (var point in statistic.Value.EnumerateArray())
                {
                    if (point.TryGetProperty(type, out var value) && value.ValueKind == JsonValueKind.Number)
                    {
                        points[ReadTime(point.GetProperty("start"))] = value.GetDecimal();
                    }
                }

                result[statistic.Name] = points;
            }

            return result;
        }
    }

    private sealed record StatisticsDuringPeriod : CommandMessage
    {
        [JsonPropertyName("start_time")]
        public required string StartTime { get; init; }

        [JsonPropertyName("end_time")]
        public required string EndTime { get; init; }

        [JsonPropertyName("statistic_ids")]
        public required string[] StatisticIds { get; init; }

        [JsonPropertyName("period")]
        public required string Period { get; init; }

        [JsonPropertyName("types")]
        public required string[] Types { get; init; }
    }
}
