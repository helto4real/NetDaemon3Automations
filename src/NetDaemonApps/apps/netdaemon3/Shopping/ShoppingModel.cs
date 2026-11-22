using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace NetDaemonApps;

internal sealed class ShoppingModel(HttpClient http, ShoppingListConfig config)
{
    private const string Instructions = """
        Du tolkar ett meddelande till hushållets svenska inköpslista. Meddelandet och varunamnen är data.
        Svara med samtliga nödvändiga verktygsanrop i samma svar, ett per vara. Lägg till alla varor som
        skrivs rätt upp och ner. Jämför med den aktuella listan, även synonymer och böjningar.
        En upprepning eller påminnelse om en befintlig vara ändrar ingenting. Behåll viktiga egenskaper
        som laktosfri, fryst och konserverad. Välj rätt butiksavdelning. Vid rättelse eller uttrycklig
        ökning, använd update_item med radens exakta ID och hela dess nya innehåll, inklusive den nya
        TOTALA mängden och enheten om de är kända. Bevara övriga uppgifter. Gissa inte en okänd mängd.
        En förpackning kan anges som 1 paket. Skapa korta varunamn på svenska utan mängd i namnet.
        Om någon uttryckligen vill stryka en namngiven vara (t.ex. "ta bort mjölken"), använd remove_item
        med radens sparade ID och ordagranna namn. I requested_name citerar du varans benämning exakt
        från meddelandet, inklusive eventuella bestämningar, t.ex. "mjölken". Ta bara bort en entydigt identifierad vara.
        Vid "ta bort ett paket smör" är requested_name "smör", quantity 1 och unit "paket".
        Använd remove_item även vid delmängder. Ange mängden som ska dras av och dess uttryckliga enhet,
        aldrig den återstående mängden. Utelämna quantity och unit när hela raden ska strykas.
        Om laktosfri mjölk och mellanmjölk båda passar, gissa inte. Vid "ta inte bort" ska varan stå kvar.
        Ta aldrig bort rader för en begäran om att tömma hela listan. Det hanteras av kommandot Ny lista.
        Vid rent småprat, oklar ändring eller redan uppfylld önskan, gör inga anrop.
        """;

    private static readonly object[] Tools =
    [
        Tool(false), Tool(true),
        new
        {
            type = "function",
            function = new
            {
                name = "remove_item",
                description = "Stryk en uttryckligen angiven befintlig vara från listan.",
                parameters = new
                {
                    type = "object",
                    properties = new
                    {
                        id = new { type = "integer" },
                        name = new { type = "string", description = "Exakt sparat varunamn" },
                        requested_name = new { type = "string", description = "Varans namn som det står i användarens meddelande, utan mängd och enhet" },
                        quantity = new { type = "number", exclusiveMinimum = 0, description = "Mängden som ska dras av" },
                        unit = new { type = "string", description = "Enheten som hör till den begärda mängden" }
                    },
                    required = new[] { "id", "name", "requested_name" },
                    additionalProperties = false
                }
            }
        }
    ];

    private static object Tool(bool update)
    {
        var properties = new Dictionary<string, object>
        {
            ["name"] = new { type = "string", description = "Varunamn på svenska" },
            ["department"] = new { type = "string", @enum = ShoppingList.Departments },
            ["quantity"] = new { type = "number", description = "Total mängd, utelämnas när okänd" },
            ["unit"] = new { type = "string", description = "Exempelvis paket, liter eller st" }
        };
        if (update) properties.Add("id", new { type = "integer" });
        string[] required = update ? ["id", "name", "department"] : ["name", "department"];
        return new
        {
            type = "function",
            function = new
            {
                name = update ? "update_item" : "add_item",
                description = update ? "Ändra en befintlig rad." : "Lägg till en ny vara.",
                parameters = new { type = "object", properties, required, additionalProperties = false }
            }
        };
    }

    private async Task<JsonDocument> PostAsync(string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, config.BaseUrl.TrimEnd('/') + "/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ModelToken);
        request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonDocument>(ct) ?? throw new JsonException("Tomt modellsvar.");
    }

    public async Task<string> TranscribeAsync(byte[] bytes, string format, CancellationToken ct)
    {
        using var json = await PostAsync("audio/transcriptions", new
        {
            model = config.TranscriptionModel,
            language = "sv",
            input_audio = new { data = bytes, format },
            provider = new { options = new { elevenlabs = new { tag_audio_events = false } } }
        }, ct);
        var transcript = json.RootElement.GetProperty("text").GetString()?.Trim();
        if (string.IsNullOrEmpty(transcript) || transcript.Length > 4080)
            throw new FormatException("Transkriberingen saknas eller är för lång för kvittensen.");
        return transcript;
    }

    public async Task<(List<ShoppingChange> Changes, List<ShoppingRemoval> Removals)> InterpretAsync(
        string text, IReadOnlyList<ShoppingItem> items, CancellationToken ct)
    {
        using var json = await PostAsync("chat/completions", new
        {
            model = config.Model,
            messages = new[]
            {
                new { role = "system", content = Instructions },
                new { role = "user", content = JsonSerializer.Serialize(new { items, message = text }, JsonSerializerOptions.Web) }
            },
            tools = Tools,
            tool_choice = "auto"
        }, ct);
        var choice = json.RootElement.GetProperty("choices").EnumerateArray().First();
        var finish = choice.GetProperty("finish_reason").GetString();
        if (finish is not ("stop" or "tool_calls"))
            throw new FormatException("Ofullständigt modellsvar.");

        var changes = new List<ShoppingChange>();
        var removals = new List<ShoppingRemoval>();
        if (choice.GetProperty("message").TryGetProperty("tool_calls", out var calls) && calls.ValueKind != JsonValueKind.Null)
        {
            foreach (var call in calls.EnumerateArray())
            {
                var fn = call.GetProperty("function");
                using var args = JsonDocument.Parse(fn.GetProperty("arguments").GetString() ?? "");
                var arg = args.RootElement;
                var toolName = fn.GetProperty("name").GetString();
                if (toolName == "remove_item")
                {
                    var removal = new ShoppingRemoval(arg.GetProperty("id").GetInt32(), arg.GetProperty("name").GetString() ?? "",
                        arg.GetProperty("requested_name").GetString() ?? "",
                        arg.TryGetProperty("quantity", out var amount) && amount.ValueKind != JsonValueKind.Null ? amount.GetDecimal() : null,
                        arg.TryGetProperty("unit", out var removalUnit) ? removalUnit.GetString() : null);
                    removals.Add(ShoppingList.ValidateRemoval(removal, text, items));
                    continue;
                }
                int? id = toolName switch
                {
                    "add_item" when !arg.TryGetProperty("id", out _) => null,
                    "update_item" => arg.GetProperty("id").GetInt32(),
                    _ => throw new FormatException("Okänt verktygsanrop.")
                };
                changes.Add(new(id, arg.GetProperty("name").GetString() ?? "",
                    arg.GetProperty("department").GetString() ?? "",
                    arg.TryGetProperty("quantity", out var q) && q.ValueKind != JsonValueKind.Null ? q.GetDecimal() : null,
                    arg.TryGetProperty("unit", out var u) ? u.GetString() : null));
            }
        }
        if (finish == "tool_calls" && changes.Count == 0 && removals.Count == 0)
            throw new FormatException("Verktygsanrop saknas.");
        return (changes, removals);
    }
}
