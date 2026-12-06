using Microsoft.Extensions.DependencyInjection;

namespace NetDaemonApps;

public sealed class ChristmasLightsConfiguration
{
    /// <summary>Season switch; on means labelled Christmas lights follow their room.</summary>
    public InputBooleanEntity SeasonSwitch { get; init; } = null!;

    public InputSelectEntity HouseModeSelect { get; init; } = null!;

    /// <summary>Home Assistant label id that marks an entity as Christmas lighting.</summary>
    public string Label { get; init; } = "julbelysning";

    /// <summary>
    /// Room light groups that voice assistants, dashboards and automations control. Christmas lights
    /// follow the group that shares their Home Assistant area.
    /// </summary>
    public IReadOnlyCollection<LightEntity> RoomGroups { get; init; } = null!;

    /// <summary>Turn the season switch on at the first Sunday of Advent and off after Tjugondag Knut.</summary>
    public bool AutomaticSeason { get; init; } = true;

    public TimeSpan SeasonCheckTime { get; init; } = new(0, 5, 0);
}

public sealed record ChristmasLight(string EntityId, string? AreaId);

/// <summary>
/// Looks up Christmas lights and room areas in the Home Assistant registry, which updates live when
/// labels or areas change in the UI.
/// </summary>
public interface IChristmasLightDirectory
{
    IReadOnlyCollection<ChristmasLight> GetLabelledLights(string labelId);

    string? GetAreaId(string entityId);
}

public sealed class HaRegistryChristmasLightDirectory(IHaRegistry registry) : IChristmasLightDirectory
{
    public IReadOnlyCollection<ChristmasLight> GetLabelledLights(string labelId) =>
        registry.GetLabel(labelId)?.Entities
            .Select(entity => new ChristmasLight(entity.EntityId, entity.Registration?.Area?.Id))
            .ToList() ?? [];

    public string? GetAreaId(string entityId) => registry.GetEntityRegistration(entityId)?.Area?.Id;
}

public static class ChristmasLightsServiceCollectionExtensions
{
    public static IServiceCollection AddChristmasLights(this IServiceCollection services) =>
        services.AddScoped<IChristmasLightDirectory, HaRegistryChristmasLightDirectory>();
}

[NetDaemonApp]
public sealed class ChristmasLightManager : ReactiveApp, IAsyncInitializable
{
    private readonly IHaContext _haContext;
    private readonly ChristmasLightsConfiguration _config;
    private readonly IChristmasLightDirectory _directory;
    private readonly INetDaemonScheduler _scheduler;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ChristmasLightManager> _logger;

    public ChristmasLightManager(
        IHaContext haContext,
        IAppConfig<ChristmasLightsConfiguration> config,
        IChristmasLightDirectory directory,
        INetDaemonScheduler scheduler,
        TimeProvider timeProvider,
        ILogger<ChristmasLightManager> logger)
    {
        _haContext = haContext;
        _config = config.Value;
        _directory = directory;
        _scheduler = scheduler;
        _timeProvider = timeProvider;
        _logger = logger;

        ValidateConfiguration(_config);
    }

    private bool IsSeasonActive => _config.SeasonSwitch.IsOn();

    public Task InitializeAsync(CancellationToken cancellationToken) => InitializeOnce(() =>
    {
        foreach (var roomGroup in _config.RoomGroups)
        {
            FollowRoomGroup(roomGroup);
        }

        SubscribeLogged(
            _config.SeasonSwitch.StateChanges().Where(change => change.Old.IsOff() && change.New.IsOn()),
            _logger,
            "turn on Christmas lights when the season starts",
            _ => TurnOnLitRooms());

        SubscribeLogged(
            _config.SeasonSwitch.StateChanges().Where(change => change.Old.IsOn() && change.New.IsOff()),
            _logger,
            "turn off Christmas lights when the season ends",
            _ => TurnOff(_directory.GetLabelledLights(_config.Label)));

        SubscribeLogged(
            _config.HouseModeSelect.StateChanges()
                .Where(change => ChristmasSeasonPolicy.ShouldSweepOff(change.New?.State)),
            _logger,
            "turn off Christmas lights when the house mode leaves evening",
            _ => TurnOff(_directory.GetLabelledLights(_config.Label)));

        if (_config.AutomaticSeason)
        {
            Track(_scheduler.RunDaily(_config.SeasonCheckTime, ApplySeasonEdge));
        }

        WarnAboutUnlinkedLights();
    }, cancellationToken);

    private void FollowRoomGroup(LightEntity roomGroup)
    {
        SubscribeLogged(
            roomGroup.StateChanges().Where(change => change.Old.IsOn() && change.New.IsOff()),
            _logger,
            $"turn off Christmas lights with {roomGroup.EntityId}",
            _ => TurnOff(LightsInRoomOf(roomGroup)));

        SubscribeLogged(
            roomGroup.StateChanges()
                .Where(change => change.Old.IsOff() && change.New.IsOn())
                .Where(_ => ChristmasSeasonPolicy.ShouldFollowTurnOn(
                    IsSeasonActive,
                    _config.HouseModeSelect.State)),
            _logger,
            $"turn on Christmas lights with {roomGroup.EntityId}",
            _ => TurnOn(LightsInRoomOf(roomGroup)));
    }

    private void TurnOnLitRooms()
    {
        if (!ChristmasSeasonPolicy.ShouldFollowTurnOn(seasonActive: true, _config.HouseModeSelect.State))
        {
            return;
        }

        TurnOn(_config.RoomGroups.Where(roomGroup => roomGroup.IsOn()).SelectMany(LightsInRoomOf));
    }

    private IEnumerable<ChristmasLight> LightsInRoomOf(LightEntity roomGroup)
    {
        var areaId = _directory.GetAreaId(roomGroup.EntityId);
        if (areaId is null)
        {
            _logger.LogWarning(
                "Room group {RoomGroup} has no area; Christmas lights cannot follow it",
                roomGroup.EntityId);
            return [];
        }

        return _directory.GetLabelledLights(_config.Label).Where(light => light.AreaId == areaId);
    }

    private void ApplySeasonEdge()
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetLocalNow().DateTime);
        switch (ChristmasSeasonPolicy.EdgeOn(today))
        {
            case ChristmasSeasonEdge.Start:
                _logger.LogInformation("First Sunday of Advent; turning on the Christmas season");
                _config.SeasonSwitch.TurnOn();
                break;
            case ChristmasSeasonEdge.End:
                _logger.LogInformation("Tjugondag Knut has passed; turning off the Christmas season");
                _config.SeasonSwitch.TurnOff();
                break;
        }
    }

    private void WarnAboutUnlinkedLights()
    {
        foreach (var light in _directory.GetLabelledLights(_config.Label).Where(light => light.AreaId is null))
        {
            _logger.LogWarning(
                "Christmas light {EntityId} has no area; it only turns off with the house mode",
                light.EntityId);
        }
    }

    private void TurnOn(IEnumerable<ChristmasLight> lights) => CallForAll("turn_on", lights);

    private void TurnOff(IEnumerable<ChristmasLight> lights) => CallForAll("turn_off", lights);

    private void CallForAll(string service, IEnumerable<ChristmasLight> lights)
    {
        var entityIds = lights.Select(light => light.EntityId).Distinct().ToList();
        if (entityIds.Count == 0)
        {
            return;
        }

        // homeassistant.turn_on/off handles both switch- and light-based Christmas lights.
        _haContext.CallService("homeassistant", service, new ServiceTarget { EntityIds = entityIds });
    }

    private static void ValidateConfiguration(ChristmasLightsConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration.SeasonSwitch);
        ArgumentNullException.ThrowIfNull(configuration.HouseModeSelect);
        ArgumentNullException.ThrowIfNull(configuration.RoomGroups);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration.Label);
        ConfigurationValidation.DailyTime(configuration.SeasonCheckTime, nameof(configuration.SeasonCheckTime));

        if (configuration.RoomGroups.Count == 0)
        {
            throw new InvalidOperationException("Christmas lights need at least one room group to follow.");
        }
    }
}
