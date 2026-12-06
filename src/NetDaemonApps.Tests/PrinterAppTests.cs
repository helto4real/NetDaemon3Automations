using HomeAssistantGenerated;
using Microsoft.Extensions.Logging;
using NetDaemon.Extensions.Tts;
using NetDaemon.HassModel.Entities;
using NetDaemonApps.Tests.Helpers;
using NSubstitute;

namespace NetDaemonApps.Tests;

public sealed class PrinterAppTests
{
    private const string FilamentHumidity = "sensor.tomas_rum_filament_box_temp_humidity";

    private readonly AppTestContext _context = AppTestContext.New();
    private readonly PrinterConfig _config = new();

    [Fact]
    public async Task PrinterApp_ShouldNotifyTomasPhone_WhenFilamentHumidityStaysTooHigh()
    {
        await StartAsync();

        _context.ChangeStateFor(FilamentHumidity).FromState(20).ToState(_config.MaximumFilamentHumidity + 5);
        _context.Scheduler.AdvanceBy(_config.HumidityAlertDelay.Ticks);

        _context.HaContext.Received(1).CallService(
            "notify",
            "mobile_app_sm_s921b",
            Arg.Any<ServiceTarget?>(),
            Arg.Is<NotifyMobileAppSmS921bParameters>(data => data.Title == "Varning! Filamentboxen har för hög fuktighet"));
    }

    [Fact]
    public async Task PrinterApp_ShouldNotNotify_WhenFilamentHumidityDropsBeforeTheDelay()
    {
        await StartAsync();

        _context.ChangeStateFor(FilamentHumidity).FromState(20).ToState(_config.MaximumFilamentHumidity + 5);
        _context.Scheduler.AdvanceBy(_config.HumidityAlertDelay.Ticks / 2);
        _context.ChangeStateFor(FilamentHumidity).FromState(_config.MaximumFilamentHumidity + 5).ToState(20);
        _context.Scheduler.AdvanceBy(_config.HumidityAlertDelay.Ticks);

        _context.HaContext.DidNotReceive().CallService(
            "notify",
            Arg.Any<string>(),
            Arg.Any<ServiceTarget?>(),
            Arg.Any<object?>());
    }

    private async Task StartAsync()
    {
        var app = new PrinterApp(
            new Entities(_context.HaContext),
            new Services(_context.HaContext),
            Substitute.For<ITextToSpeechService>(),
            _context.Scheduler,
            Substitute.For<ILogger<PrinterApp>>(),
            new FakeAppConfig<PrinterConfig>(_config));
        await app.InitializeAsync(CancellationToken.None);
    }
}
