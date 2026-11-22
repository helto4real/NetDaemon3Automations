using System.Net.Http;
using System.Net.Http.Json;
using System.IO;
using System.Text.Json;

namespace NetDaemonApps;

internal sealed record ShoppingVoice(string FileId, string? MimeType, long? FileSize);
internal sealed record ShoppingUpdate(long UpdateId, long? MessageId, string? Text, ShoppingVoice? Voice = null);

internal sealed class ShoppingTelegram(HttpClient http, string token, long chatId)
{
    private static readonly string[] MessageUpdates = ["message"];

    public async Task<ShoppingUpdate?> ReceiveAsync(long? offset, CancellationToken ct)
    {
        using var result = await CallAsync("getUpdates", new { offset, timeout = 25, limit = 1, allowed_updates = MessageUpdates }, ct);
        var updates = result.RootElement.GetProperty("result");
        if (updates.GetArrayLength() == 0) return null;
        var update = updates[0];
        var id = update.GetProperty("update_id").GetInt64();
        if (update.TryGetProperty("message", out var message) &&
            message.GetProperty("chat").GetProperty("id").GetInt64() == chatId &&
            message.GetProperty("chat").GetProperty("type").GetString() is "group" or "supergroup" &&
            message.TryGetProperty("from", out var sender) && !sender.GetProperty("is_bot").GetBoolean() &&
            !message.TryGetProperty("sender_chat", out _))
        {
            var messageId = message.GetProperty("message_id").GetInt64();
            if (message.TryGetProperty("text", out var text) && !string.IsNullOrWhiteSpace(text.GetString()))
                return new(id, messageId, text.GetString());
            if (message.TryGetProperty("voice", out var voice) && voice.TryGetProperty("file_id", out var fileId)
                && fileId.GetString() is { Length: > 0 } file)
                return new(id, messageId, null, new(file,
                    voice.TryGetProperty("mime_type", out var mime) ? mime.GetString() : null,
                    voice.TryGetProperty("file_size", out var size) ? size.GetInt64() : null));
        }
        return new(id, null, null);
    }

    public async Task<(byte[] Bytes, string Format)> DownloadVoiceAsync(ShoppingVoice voice, CancellationToken ct)
    {
        const int maxBytes = 20 * 1024 * 1024; // Telegram Bot API download limit.
        if (voice.FileSize > maxBytes) throw new FormatException("För stor ljudfil.");
        using var file = await CallAsync("getFile", new { file_id = voice.FileId }, ct);
        var path = file.RootElement.GetProperty("result").GetProperty("file_path").GetString();
        if (string.IsNullOrWhiteSpace(path)) throw new FormatException("Ljudfilens sökväg saknas.");
        var format = voice.MimeType?.Split(';')[0].Trim().ToLowerInvariant() switch
        {
            "audio/ogg" or "application/ogg" => "ogg",
            "audio/mpeg" or "audio/mp3" => "mp3",
            "audio/mp4" or "audio/m4a" or "audio/x-m4a" => "m4a",
            _ => Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".oga" or ".ogg" or ".opus" => "ogg",
                ".m4a" => "m4a",
                ".mp3" => "mp3",
                _ => throw new FormatException("Okänt ljudformat.")
            }
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(http.Timeout);
        using var response = await http.GetAsync($"https://api.telegram.org/file/bot{token}/{path}",
            HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(maxBytes, timeout.Token);
        var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
        if (bytes.Length == 0) throw new FormatException("Tom ljudfil.");
        return (bytes, format);
    }

    public async Task SendAsync(string text, CancellationToken ct)
    {
        using var result = await CallAsync("sendMessage", new { chat_id = chatId, text }, ct);
    }

    private async Task<JsonDocument> CallAsync(string method, object body, CancellationToken ct)
    {
        // Do not log request URLs or error bodies: Telegram embeds the token in the URL.
        using var response = await http.PostAsJsonAsync($"https://api.telegram.org/bot{token}/{method}", body, ct);
        response.EnsureSuccessStatusCode();
        var json = await response.Content.ReadFromJsonAsync<JsonDocument>(ct) ?? throw new JsonException();
        if (!json.RootElement.GetProperty("ok").GetBoolean())
        {
            json.Dispose();
            throw new HttpRequestException("Telegram avvisade anropet.");
        }
        return json;
    }
}
