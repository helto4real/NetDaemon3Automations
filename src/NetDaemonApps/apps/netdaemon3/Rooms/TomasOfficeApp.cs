using System.Reactive.Concurrency;

namespace NetDaemonApps;

public sealed class TomasOfficeConfig
{
    public string BlindsMqttDevice { get; init; } = "tomas_rum_knapp_rullgardin";

    /// <summary>Whole-room presence; anyone detected anywhere in the office.</summary>
    public BinarySensorEntity RoomOccupancy { get; init; } = null!;

    /// <summary>Presence in the desk zone of the room sensor.</summary>
    public BinarySensorEntity DeskOccupancy { get; init; } = null!;

    public TimeSpan KeyLightAbsenceTimeout { get; init; } = TimeSpan.FromMinutes(20);

    public TimeSpan WardrobeDoorDebounce { get; init; } = TimeSpan.FromSeconds(1);

    public TimeSpan WardrobeOpenTimeout { get; init; } = TimeSpan.FromMinutes(5);

    public TimeSpan WardrobeLightTimeout { get; init; } = TimeSpan.FromMinutes(30);
}

[NetDaemonApp]
public sealed class TomasOfficeApp : ReactiveApp, IAsyncInitializable
{
    private readonly Entities _entities;
    private readonly IScheduler _scheduler;
    private readonly ITriggerManager _triggerManager;
    private readonly ILogger<TomasOfficeApp> _logger;
    private readonly TomasOfficeConfig _config;

    public TomasOfficeApp(
        Entities entities,
        ITriggerManager triggerManager,
        IScheduler scheduler,
        ILogger<TomasOfficeApp> logger,
        IAppConfig<TomasOfficeConfig> config)
    {
        _entities = entities;
        _scheduler = scheduler;
        _triggerManager = triggerManager;
        _logger = logger;
        _config = config.Value;

        ArgumentException.ThrowIfNullOrWhiteSpace(_config.BlindsMqttDevice);
        ArgumentNullException.ThrowIfNull(_config.RoomOccupancy);
        ArgumentNullException.ThrowIfNull(_config.DeskOccupancy);
        ConfigurationValidation.Positive(
            _config.KeyLightAbsenceTimeout,
            nameof(TomasOfficeConfig.KeyLightAbsenceTimeout));
        ConfigurationValidation.NonNegative(
            _config.WardrobeDoorDebounce,
            nameof(TomasOfficeConfig.WardrobeDoorDebounce));
        ConfigurationValidation.Positive(
            _config.WardrobeOpenTimeout,
            nameof(TomasOfficeConfig.WardrobeOpenTimeout));
        ConfigurationValidation.Positive(
            _config.WardrobeLightTimeout,
            nameof(TomasOfficeConfig.WardrobeLightTimeout));
    }

    private bool IsNight => _entities.InputSelect.HouseModeSelect.State == HouseModeCodec.Night;

    private bool IsEvening => _entities.InputSelect.HouseModeSelect.State == HouseModeCodec.Evening;

    private bool SomeoneIsInRoom =>
        new OfficePresence(_config.RoomOccupancy.IsOn(), _config.DeskOccupancy.IsOn()).Occupied;

    public Task InitializeAsync(CancellationToken cancellationToken) => InitializeOnce(() =>
    {
        InitializeBlinds();
        InitializeDeskLights();
        InitializeKeyLight();
        InitializeAmbientLighting();
        InitializeWardrobeLight();

    }, cancellationToken);

    private void InitializeBlinds()
    {
        SubscribeLogged(
            _triggerManager.RegisterMqttActionTrigger(_config.BlindsMqttDevice).Where(action => action is not null),
            _logger,
            "control Tomas office blinds",
            action =>
            {
                switch (action)
                {
                    case HomeAssistantStates.Open:
                        _entities.Cover.TomasRumRullgardin.OpenCover();
                        break;
                    case HomeAssistantStates.Close:
                        _entities.Cover.TomasRumRullgardin.CloseCover();
                        break;
                }
            });
    }

    private void InitializeDeskLights()
    {
        SubscribeLogged(
            PresenceChanges().Where(state => state.Occupied),
            _logger,
            "update office desk light",
            state =>
            {
                var color = state.AtDesk ? DeskSceneColors.AtDesk : DeskSceneColors.NotAtDesk;
                _entities.Light.TomasRumLedSkrivbord.TurnOn(rgbColor: color);
            });

        SubscribeLogged(
            PresenceChanges().Where(state => !state.Occupied),
            _logger,
            "turn off office desk light",
            _ => _entities.Light.TomasRumLedSkrivbord.TurnOff());
    }

    private void InitializeKeyLight()
    {
        SubscribeLogged(
            _config.DeskOccupancy.StateChanges()
                .Where(change => change.New.IsOn() && _entities.Light.ElgatoKeyLight.IsOff()),
            _logger,
            "turn on office key light",
            _ => _entities.Light.ElgatoKeyLight.TurnOn(brightnessPct: 6, colorTempKelvin: 4800));

        SubscribeLogged(
            _config.DeskOccupancy.StateChanges()
                .WhenStateIsFor(
                    state => state.IsOff() && _entities.Light.ElgatoKeyLight.IsOn(),
                    _config.KeyLightAbsenceTimeout,
                    _scheduler),
            _logger,
            "turn off office key light",
            _ => _entities.Light.ElgatoKeyLight.TurnOff());
    }

    private void InitializeAmbientLighting()
    {
        SubscribeLogged(
            _entities.Cover.TomasRumRullgardin.StateChanges()
                .Where(change => change.New?.State == HomeAssistantStates.Closed && SomeoneIsInRoom),
            _logger,
            "turn on office ambient light from blinds",
            _ => TurnOnAmbientLight());

        SubscribeLogged(
            _entities.Cover.TomasRumRullgardin.StateChanges()
                .Where(change => change.New?.State == HomeAssistantStates.Open && !IsNight && !IsEvening),
            _logger,
            "turn off office ambient light from blinds",
            _ => TurnOffAmbientLight());

        SubscribeLogged(
            PresenceChanges().Where(state =>
                (IsNight || !IsNight && !IsEvening && _entities.Cover.TomasRumRullgardin.State == HomeAssistantStates.Closed) &&
                state.Occupied),
            _logger,
            "turn on office ambient light from presence",
            _ => TurnOnAmbientLight());

        SubscribeLogged(
            PresenceChanges().Where(state =>
                (IsNight || !IsNight && !IsEvening && _entities.Cover.TomasRumRullgardin.State == HomeAssistantStates.Closed) &&
                !state.Occupied),
            _logger,
            "turn off office ambient light from presence",
            _ => TurnOffAmbientLight());
    }

    private void InitializeWardrobeLight()
    {
        SubscribeLogged(
            _entities.BinarySensor.TomasRumDoorSensorWardrobe.StateChanges()
                .WhenStateIsFor(state => state.IsOn(), _config.WardrobeDoorDebounce, _scheduler),
            _logger,
            "turn on wardrobe light",
            _ => _entities.Light.TomasRumLedlampaGarderob.TurnOn());

        SubscribeLogged(
            _entities.BinarySensor.TomasRumDoorSensorWardrobe.StateChanges()
                .WhenStateIsFor(state => state.IsOn(), _config.WardrobeOpenTimeout, _scheduler),
            _logger,
            "turn off wardrobe light after open timeout",
            _ => _entities.Light.TomasRumLedlampaGarderob.TurnOff());

        SubscribeLogged(
            _entities.Light.TomasRumLedlampaGarderob.StateChanges()
                .WhenStateIsFor(state => state.IsOn(), _config.WardrobeLightTimeout, _scheduler),
            _logger,
            "turn off wardrobe light after safety timeout",
            _ => _entities.Light.TomasRumLedlampaGarderob.TurnOff());

        SubscribeLogged(
            _entities.BinarySensor.TomasRumDoorSensorWardrobe.StateChanges()
                .WhenStateIsFor(state => state.IsOff(), _config.WardrobeDoorDebounce, _scheduler),
            _logger,
            "turn off wardrobe light when door closes",
            _ => _entities.Light.TomasRumLedlampaGarderob.TurnOff());
    }

    // Merge rather than CombineLatest: CombineLatest stays silent until both sensors have changed
    // since start, so an idle or empty zone would block every presence-driven light.
    private IObservable<OfficePresence> PresenceChanges() =>
        _config.RoomOccupancy.StateChanges()
            .Select(change => new OfficePresence(change.New.IsOn(), _config.DeskOccupancy.IsOn()))
            .Merge(_config.DeskOccupancy.StateChanges()
                .Select(change => new OfficePresence(_config.RoomOccupancy.IsOn(), change.New.IsOn())));

    private void TurnOnAmbientLight()
    {
        _entities.Light.TomasRum.TurnOn();
        _entities.Light.TomasRumLedBokhylla.TurnOn(
            rgbColor: DeskSceneColors.NotAtDesk,
            brightnessPct: 59,
            transition: 0);
    }

    private void TurnOffAmbientLight()
    {
        _entities.Light.TomasRum.TurnOff();
        _entities.Light.TomasRumLedBokhylla.TurnOff();
    }
}

internal readonly record struct OfficePresence(bool RoomOn, bool AtDesk)
{
    public bool Occupied => RoomOn || AtDesk;
}

public static class DeskSceneColors
{
    public static IReadOnlyList<int> AtDesk { get; } = [255, 228, 205];

    public static IReadOnlyList<int> NotAtDesk { get; } = [0, 0, 255];
}
