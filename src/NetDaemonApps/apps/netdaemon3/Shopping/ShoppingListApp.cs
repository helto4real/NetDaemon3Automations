using System.IO;
using System.Net.Http;
using Microsoft.Extensions.Configuration;

namespace NetDaemonApps;

public sealed class ShoppingListConfig
{
    public bool Enabled { get; init; }
    public bool AiEnabled { get; init; } = true;
    public long ChatId { get; init; }
    public string DatabasePath { get; init; } = "";
    public string StorageKey { get; init; } = "";
    public string TelegramToken { get; init; } = "";
    public string ModelToken { get; init; } = "";
    public string BaseUrl { get; init; } = "https://openrouter.ai/api/v1";
    public string Model { get; init; } = "google/gemini-2.5-flash-lite";
    public string TranscriptionModel { get; init; } = "elevenlabs/scribe-v2";

    internal void Validate()
    {
        if (!Enabled) return;
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(ChatId, 0L);
        if (!Path.IsPathFullyQualified(DatabasePath))
            throw new ArgumentException("ShoppingList:DatabasePath must be an absolute persistent path.");
        var tokenParts = TelegramToken.Split(':');
        if (tokenParts.Length != 2 || !long.TryParse(tokenParts[0], out var botId) || botId <= 0 ||
            tokenParts[1].Length == 0 || tokenParts[1].Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
            throw new ArgumentException("Invalid ShoppingList:TelegramToken.");
        ArgumentException.ThrowIfNullOrWhiteSpace(Model);
        ArgumentException.ThrowIfNullOrWhiteSpace(TranscriptionModel);
        if (AiEnabled) ArgumentException.ThrowIfNullOrWhiteSpace(ModelToken);
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == Uri.UriSchemeHttps || (uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("Invalid ShoppingList:BaseUrl.");
        if (Convert.FromBase64String(StorageKey).Length != 32)
            throw new ArgumentException("ShoppingList:StorageKey must contain 32 base64-encoded key bytes.");
    }
}

[NetDaemonApp]
public sealed class ShoppingListApp : ReactiveApp, IAsyncInitializable
{
    private readonly ShoppingListConfig _config;
    private readonly TimeProvider _clock;
    private readonly ILogger<ShoppingListApp> _logger;

    public ShoppingListApp(IConfiguration configuration, TimeProvider clock, ILogger<ShoppingListApp> logger)
    {
        _config = configuration.GetSection("ShoppingList").Get<ShoppingListConfig>() ?? new();
        _config.Validate();
        _clock = clock;
        _logger = logger;
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => InitializeOnce(() =>
    {
        if (_config.Enabled)
            Track(Observable.FromAsync(RunAsync).Subscribe(_ => { },
                ex => _logger.LogError("Shopping worker stopped ({ErrorType}).", ex.GetType().Name)));
    }, cancellationToken);

    private async Task RunAsync(CancellationToken ct)
    {
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(60) };
        using var store = new ShoppingListStore(_config.DatabasePath, Convert.FromBase64String(_config.StorageKey), _config.ChatId);
        _ = store.Read(); // Fail at startup for a mismatched group or storage key.
        var worker = new ShoppingWorker(store, new(http, _config.TelegramToken, _config.ChatId),
            new(http, _config),
            _config.AiEnabled, _clock, _logger);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await worker.PollOnceAsync(ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("Shopping poll or receipt failed ({ErrorType}, HTTP {Status}). Retrying.",
                    ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
                await Task.Delay(TimeSpan.FromSeconds(5), _clock, ct);
            }
        }
    }
}
