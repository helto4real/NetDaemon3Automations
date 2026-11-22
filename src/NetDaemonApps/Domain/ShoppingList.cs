using System.Globalization;
using System.Text.RegularExpressions;

namespace NetDaemonApps;

public sealed record ShoppingItem(int Id, string Name, string Department, decimal? Quantity, string? Unit);
public sealed record ShoppingChange(int? ExistingId, string Name, string Department, decimal? Quantity, string? Unit);
public sealed record ShoppingRemoval(int Id, string Name, string RequestedName, decimal? Quantity = null, string? Unit = null);

internal sealed class UnclearShoppingRemovalException(string reply = "Vilken vara vill du ta bort? Skriv ”ta bort” följt av hela varunamnet från listan.") : Exception(reply);

public static partial class ShoppingList
{
    public static IReadOnlyList<string> Departments { get; } = Array.AsReadOnly(new[]
    {
        "Frukt & grönt", "Bröd", "Kött & chark", "Fisk & skaldjur", "Mejeri",
        "Skafferi", "Dryck", "Godis & snacks", "Frys", "Hushåll", "Hygien", "Övrigt"
    });

    // Telegram users commonly use the definite form, while the list stores "mjölk" or "bananer".
    private static readonly string[] SwedishEndings = ["orna", "arna", "erna", "na", "en", "et", "ar", "or", "er", "a"];

    [GeneratedRegex(@"\b(?:(?:ta|plocka)\s+(?:inte|aldrig)\s+bort|(?:stryk|radera)\s+(?:inte|aldrig)|(?:inte|aldrig)\s+(?:ta bort|stryka|plocka bort|radera))\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NegatedRemoval();

    [GeneratedRegex(@"\A(?:ta\s+bort|plocka\s+bort|stryk|radera)\s+(?<name>.+)\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RemovalCommand();

    [GeneratedRegex(@"(?<![\p{L}\p{N}.,/+\-])(?<amount>[0-9]+(?:[.,][0-9]+)?|en|ett|två|tre|fyra|fem|sex|sju|åtta|nio|tio)\s+(?:(?<unit>[\p{L}]+)\s+)?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuantityBeforeName();

    private static decimal ReadQuantity(Match match) => match.Groups["amount"].Value.ToLowerInvariant() switch
    {
        "en" or "ett" => 1,
        "två" => 2,
        "tre" => 3,
        "fyra" => 4,
        "fem" => 5,
        "sex" => 6,
        "sju" => 7,
        "åtta" => 8,
        "nio" => 9,
        "tio" => 10,
        var digits => decimal.Parse(digits.Replace(',', '.'), CultureInfo.InvariantCulture)
    };

    private static string ComparableUnit(string? unit) => unit?.Trim().ToLowerInvariant() switch
    {
        null or "" or "styck" or "stycken" or "st." => "st",
        "pkt" or "förpackning" or "förpackningar" => "paket",
        "l" => "liter",
        "kg" => "kilo",
        "kilogram" => "kilo",
        "g" => "gram",
        var other => other
    };

    internal static ShoppingRemoval? FindExactRemoval(string message, IReadOnlyList<ShoppingItem> items)
    {
        var match = RemovalCommand().Match(message);
        if (!match.Success || NegatedRemoval().IsMatch(message)) return null;
        var name = match.Groups["name"].Value.TrimEnd('.', '!').TrimEnd();
        var item = items.FirstOrDefault(i => i.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (item is not null) return new(item.Id, item.Name, name);
        // Prefer the complete product name, e.g. "laktosfri mjölk" before "mjölk".
        foreach (var candidate in items.OrderByDescending(i => i.Name.Length))
        {
            if (!name.EndsWith(candidate.Name, StringComparison.OrdinalIgnoreCase)) continue;
            var prefix = name[..^candidate.Name.Length];
            var amount = QuantityBeforeName().Match(prefix);
            if (amount.Success && amount.Index == 0)
                return new(candidate.Id, candidate.Name, candidate.Name, ReadQuantity(amount), amount.Groups["unit"].Value);
        }
        return null;
    }

    private static string WordStem(string word)
    {
        foreach (var ending in SwedishEndings)
            if (word.Length - ending.Length >= 3 && word.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
                return word[..^ending.Length];
        return word;
    }

    internal static ShoppingRemoval ValidateRemoval(ShoppingRemoval removal, string message, IReadOnlyList<ShoppingItem> items)
    {
        if (NegatedRemoval().IsMatch(message))
            throw new UnclearShoppingRemovalException("Varorna står kvar. Skriv en separat begäran om du vill ta bort en vara.");
        var requested = removal.RequestedName.Trim();
        if (requested.Length is 0 or > 160) throw new UnclearShoppingRemovalException();
        var quote = Regex.Match(message,
                @"(?<![\p{L}\p{N}])" + Regex.Escape(requested) + @"(?![\p{L}\p{N}])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!quote.Success) throw new UnclearShoppingRemovalException();
        var amount = QuantityBeforeName().Match(message[..quote.Index]);
        if (amount.Success)
            removal = removal with { Quantity = ReadQuantity(amount), Unit = amount.Groups["unit"].Value };

        var exact = items.FirstOrDefault(i => i.Name.Equals(requested, StringComparison.OrdinalIgnoreCase));
        if (exact?.Id == removal.Id) return removal;
        var words = requested.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(WordStem).ToArray();
        var matches = items.Where(item =>
        {
            var nameWords = item.Name.Split([' ', '-', '/'], StringSplitOptions.RemoveEmptyEntries).Select(WordStem).ToArray();
            return words.All(word => nameWords.Any(name => name.Equals(word, StringComparison.OrdinalIgnoreCase) ||
                (word.Length >= 3 && name.EndsWith(word, StringComparison.OrdinalIgnoreCase))));
        }).Take(2).ToArray();
        if (matches.Length != 1 || matches[0].Id != removal.Id)
            throw new UnclearShoppingRemovalException();
        return removal;
    }

    public static (List<ShoppingItem> Items, HashSet<int> Added) Apply(
        IReadOnlyList<ShoppingItem> current, IReadOnlyList<ShoppingChange> changes,
        IReadOnlyList<ShoppingRemoval>? removals = null)
    {
        var items = current.ToList();
        var added = new HashSet<int>();
        var nextId = current.Count == 0 ? 1 : checked(current.Max(item => item.Id) + 1);
        foreach (var change in changes)
        {
            var name = change.Name.Trim();
            var unit = change.Unit?.Trim();
            if (name.Length is 0 or > 120 || name.Any(char.IsControl) ||
                !Departments.Contains(change.Department) || change.Quantity is <= 0 ||
                unit?.Length > 30 || unit?.Any(char.IsControl) == true ||
                (!string.IsNullOrEmpty(unit) && change.Quantity is null))
                throw new FormatException("Ogiltig vara, avdelning eller mängd.");

            var duplicate = items.FindIndex(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase));
            if (change.ExistingId is int id)
            {
                var index = items.FindIndex(item => item.Id == id);
                if (index < 0 || added.Contains(id) || (duplicate >= 0 && duplicate != index))
                    throw new FormatException("Uppdateringen avser en okänd eller motstridig rad.");
                items[index] = new(id, name, change.Department, change.Quantity, unit);
            }
            else if (duplicate < 0)
            {
                added.Add(nextId);
                items.Add(new(nextId++, name, change.Department, change.Quantity, unit));
            }
        }

        var removedIds = new HashSet<int>();
        foreach (var removal in removals ?? [])
        {
            var index = items.FindIndex(item => item.Id == removal.Id && item.Name == removal.Name);
            if (index < 0 || !removedIds.Add(removal.Id) || added.Contains(removal.Id) || changes.Any(c => c.ExistingId == removal.Id)
                || (removal.Quantity is null && !string.IsNullOrWhiteSpace(removal.Unit)))
                throw new FormatException("Borttagningen avser en okänd eller motstridig rad.");
            if (removal.Quantity is decimal amount)
            {
                var row = items[index];
                if (row.Quantity is not decimal total || ComparableUnit(row.Unit) != ComparableUnit(removal.Unit) ||
                    amount <= 0 || amount > total)
                    throw new UnclearShoppingRemovalException($"Kontrollera mängden och enheten för {row.Name}. Listan är oförändrad.");
                if (amount < total)
                {
                    items[index] = row with { Quantity = total - amount };
                    continue;
                }
            }
            items.RemoveAt(index);
        }
        return (items, added);
    }

    public static List<string> Render(IReadOnlyList<ShoppingItem> items, IReadOnlySet<int>? added = null,
        IReadOnlyList<ShoppingRemoval>? removed = null)
    {
        var culture = CultureInfo.GetCultureInfo("sv-SE");
        var pages = new List<string>();
        var page = new System.Text.StringBuilder();
        void AppendSection(string heading, IEnumerable<string> lines)
        {
            var first = true;
            foreach (var line in lines)
            {
                if (page.Length + heading.Length + line.Length + 4 > 4096)
                {
                    pages.Add(page.ToString().TrimEnd());
                    page.Clear();
                    first = true;
                }
                if (first)
                {
                    if (page.Length > 0) page.AppendLine();
                    page.AppendLine(heading);
                    first = false;
                }
                page.AppendLine(line);
            }
        }
        if (removed is { Count: > 0 })
            AppendSection("Borttaget", removed.Select(r => r.Quantity is decimal q
                ? $"• {r.Name} — {q.ToString("G29", culture)} {r.Unit}".TrimEnd() : "• " + r.Name));
        foreach (var department in Departments)
        {
            var rows = items.Where(i => i.Department == department).OrderBy(i => i.Name, StringComparer.Create(culture, true));
            AppendSection(department, rows.Select(item =>
            {
                var mark = added?.Contains(item.Id) == true ? "✅ " : "• ";
                var amount = item.Quantity is decimal q ? $" — {q.ToString("G29", culture)} {item.Unit}".TrimEnd() : "";
                return mark + item.Name + amount;
            }));
        }
        if (items.Count == 0)
            AppendSection("Inköpslistan är tom.", [""]);
        pages.Add(page.ToString().TrimEnd());
        return pages;
    }
}
