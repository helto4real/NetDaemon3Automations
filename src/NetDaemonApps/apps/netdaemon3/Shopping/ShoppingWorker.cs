using System.IO;
using System.Net.Http;
using System.Text.Json;

namespace NetDaemonApps;

internal sealed class ShoppingWorker(ShoppingListStore store, ShoppingTelegram telegram, ShoppingModel model,
    bool aiEnabled, TimeProvider clock, ILogger logger)
{
    private long? _offset;

    public async Task PollOnceAsync(CancellationToken ct)
    {
        var state = store.Read();
        // Telegram may deliver a receipt twice after an interrupted send, but the changes are committed once.
        while (state.Pending.Count > 0)
        {
            await telegram.SendAsync(state.Pending[0], ct);
            state.Pending.RemoveAt(0);
            store.Save(state);
            logger.LogInformation("Shopping receipt delivered.");
        }

        var update = await telegram.ReceiveAsync(_offset, ct);
        if (update is null)
        {
            // Empty getUpdates acknowledged the previous offset. IDs can restart randomly after a week of inactivity.
            _offset = null;
            return;
        }

        if (update.MessageId is long id && !state.Handled.ContainsKey(id))
        {
            state = update.Voice is { } voice
                ? await HandleVoiceAsync(state, voice, ct)
                : await HandleAsync(state, update.Text!.Trim(), ct);
            var now = clock.GetUtcNow();
            foreach (var expired in state.Handled.Where(pair => pair.Value < now.AddDays(-2)).Select(pair => pair.Key).ToArray())
                state.Handled.Remove(expired);
            state.Handled[id] = now;
            store.Save(state);
        }
        _offset = update.UpdateId + 1;
    }

    private async Task<ShoppingState> HandleVoiceAsync(ShoppingState state, ShoppingVoice voice, CancellationToken ct)
    {
        if (!aiEnabled) return state with { Pending = ["AI-tolkningen är pausad."] };
        string transcript;
        try
        {
            var (bytes, format) = await telegram.DownloadVoiceAsync(voice, ct);
            transcript = await model.TranscribeAsync(bytes, format, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsMessageFailure(ex))
        {
            logger.LogWarning("Shopping voice request failed ({ErrorType}, HTTP {Status}).",
                ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            return state with { Pending = ["Kunde inte tyda röstmeddelandet. Skicka ett kortare eller tydligare klipp, eller skriv i gruppen."] };
        }

        // Speech transcription typically supplies sentence punctuation even for standalone commands.
        var result = await HandleAsync(state, transcript.TrimEnd('.', '!').TrimEnd(), ct);
        var pages = result.Pending.Count > 0 ? result.Pending : ShoppingList.Render(result.Items);
        var heard = $"Jag hörde ”{transcript}”";
        if (heard.Length + 2 + pages[0].Length <= 4096)
            pages[0] = heard + "\n\n" + pages[0];
        else
            pages.Insert(0, heard);
        return result with { Pending = pages };
    }

    private static bool IsMessageFailure(Exception ex) => ex is
        HttpRequestException or OperationCanceledException or JsonException or FormatException or
        KeyNotFoundException or InvalidOperationException or OverflowException or IOException;

    private async Task<ShoppingState> HandleAsync(ShoppingState state, string text, CancellationToken ct)
    {
        if (string.Equals(text, "Visa inköpslistan", StringComparison.OrdinalIgnoreCase))
            return state with { Pending = ShoppingList.Render(state.Items) };
        if (string.Equals(text, "Ny lista", StringComparison.OrdinalIgnoreCase))
            return state with { Items = [], Pending = ["En ny, tom inköpslista är klar."] };
        if (!aiEnabled)
            return state with { Pending = ["AI-tolkningen är pausad."] };

        try
        {
            var exactRemoval = ShoppingList.FindExactRemoval(text, state.Items);
            (List<ShoppingChange> changes, List<ShoppingRemoval> removals) = exactRemoval is null
                ? await model.InterpretAsync(text, state.Items, ct)
                : ([], [exactRemoval]);
            if (changes.Count == 0 && removals.Count == 0) return state;
            var (items, added) = ShoppingList.Apply(state.Items, changes, removals);
            return state with { Items = items, Pending = ShoppingList.Render(items, added, removals) };
        }
        catch (UnclearShoppingRemovalException ex)
        {
            return state with { Pending = [ex.Message] };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && IsMessageFailure(ex))
        {
            logger.LogWarning("Shopping model request failed ({ErrorType}, HTTP {Status}).",
                ex.GetType().Name, (ex as HttpRequestException)?.StatusCode);
            return state with { Pending = ["Kunde inte tolka meddelandet. Listan är oförändrad. Försök igen."] };
        }
    }
}
