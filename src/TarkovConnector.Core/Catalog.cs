using System.Text.Json;

namespace TarkovConnector.Core;

public sealed record TraderOffer(string TraderId, string TraderName, double Price, string Currency, double PriceRub);

public sealed record Item(
    string Id, string Name, string ShortName, string IconLink, int Width, int Height, double BasePrice,
    IReadOnlySet<string> Types, int MinLevelForFlea,
    double? FleaPrice, DateTimeOffset? FleaScanned, IReadOnlyList<TraderOffer> SellToTraders)
{
    /// <summary>A picture of the item as it looks in the inventory, name included.</summary>
    public string? GridImageLink { get; init; }
    public int Slots => Math.Max(1, Width * Height);
    /// <summary>How many fit in one inventory tile.</summary>
    public int StackSize { get; init; } = 1;
    public bool IsGun => Types.Contains("gun");
    /// <summary>Roubles, dollars and euros.</summary>
    public bool IsMoney => Id is "5449016a4bdc2d6f028b456f" or "5696686a4bdc2da3298b456a" or "569668774bdc2da2298b4568";
    public bool IsPreset => Types.Contains("preset");
}

public sealed record TaskPrerequisite(string TaskId, IReadOnlySet<string> Statuses);
public sealed record TaskObjective(
    string Id, string Type, string Description, int Count, bool Optional, bool FoundInRaid, IReadOnlyList<string> ItemIds);
public sealed record TraderLevelRequirement(string TraderId, int Level);
public sealed record KeyGroup(IReadOnlyList<string> Keys);
/// <param name="HasUnverifiedGate">
/// True when the task is also locked behind something we can't check: a hidden progress counter, trader dialogue or reputation.
/// </param>
public sealed record GameTask(
    string Id, string Name, string TraderName, int MinPlayerLevel, string Faction, bool Kappa, string? WikiLink,
    IReadOnlyList<TaskPrerequisite> Prerequisites, IReadOnlyList<TraderLevelRequirement> TraderLevels, bool HasUnverifiedGate,
    IReadOnlyList<TaskObjective> Objectives, IReadOnlyList<KeyGroup> NeededKeys);

public sealed record Trader(string Id, string Name, int MaxLevel);
public sealed record StationItem(string Id, string ItemId, int Count, bool FoundInRaid);
public sealed record StationPrerequisite(string StationId, int Level);
public sealed record StationLevel(int Level, IReadOnlyList<StationItem> Items, IReadOnlyList<StationPrerequisite> Stations);
public sealed record Station(string Id, string Name, string NormalizedName, IReadOnlyList<StationLevel> Levels);

/// <param name="Currency">Currency that flea offers are listed in for this mode (roubles unless the mode forbids them).</param>
/// <param name="CurrencyRate">Rouble value of one unit of <paramref name="Currency"/>.</param>
public sealed record FleaRules(bool Enabled, int MinPlayerLevel, double OfferFeeRate, double RequirementFeeRate, string Currency, double CurrencyRate);

/// <summary>Static game data for one game mode, parsed from the tarkov.dev JSON API.</summary>
public sealed class Catalog
{
    public const string RoubleId = "5449016a4bdc2d6f028b456f";
    public const string DollarId = "5696686a4bdc2da3298b456a";
    public const string EuroId = "569668774bdc2da2298b4568";
    public static readonly IReadOnlySet<string> CurrencyIds = new HashSet<string> { RoubleId, DollarId, EuroId };

    public required IReadOnlyDictionary<string, Item> Items { get; init; }
    public required IReadOnlyDictionary<string, GameTask> Tasks { get; init; }
    public required IReadOnlyDictionary<string, Station> Stations { get; init; }
    public required IReadOnlyDictionary<string, Trader> Traders { get; init; }
    public required FleaRules Flea { get; init; }
    public IReadOnlyList<StoryChapter> Story { get; init; } = [];

    public IEnumerable<Item> Search(string query, int limit = 25)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return [];
        const StringComparison ic = StringComparison.OrdinalIgnoreCase;
        var q = string.Join(' ', words);
        return Items.Values
            .Where(i => !i.IsPreset && words.All(w => i.Name.Contains(w, ic) || i.ShortName.Contains(w, ic)))
            .OrderBy(i => i.ShortName.Equals(q, ic) || i.Name.Equals(q, ic) ? 0
                : i.ShortName.StartsWith(q, ic) || i.Name.StartsWith(q, ic) ? 1 : 2)
            .ThenBy(i => i.Name.Length).ThenBy(i => i.Name, StringComparer.Ordinal)
            .Take(limit);
    }
}

public static class CatalogParser
{
    public static Catalog Parse(RawGameData raw)
    {
        var itemNames = Strings(raw.ItemStrings);
        var taskNames = Strings(raw.TaskStrings);
        var hideoutNames = Strings(raw.HideoutStrings);
        var traderNames = Strings(raw.TraderStrings);

        using var tradersDoc = JsonDocument.Parse(raw.Traders);
        var traders = tradersDoc.RootElement.GetProperty("data").EnumerateObject()
            .ToDictionary(t => t.Name, t => new Trader(t.Name,
                Translate(traderNames, t.Value.GetProperty("name").GetString()!), Math.Max(1, Array(t.Value, "levels").Count())));
        string TraderName(string id) => traders.TryGetValue(id, out var t) ? t.Name : id;

        using var itemsDoc = JsonDocument.Parse(raw.Items);
        var itemData = itemsDoc.RootElement.GetProperty("data");
        var rawItems = itemData.GetProperty("items");
        var flea = ParseFlea(itemData.GetProperty("fleaMarket"), rawItems);
        var items = rawItems.EnumerateObject().ToDictionary(p => p.Name, p => ParseItem(p.Value, itemNames, TraderName, flea));

        using var tasksDoc = JsonDocument.Parse(raw.Tasks);
        var tasks = tasksDoc.RootElement.GetProperty("data").GetProperty("tasks").EnumerateObject()
            .ToDictionary(p => p.Name, p => ParseTask(p.Value, taskNames, TraderName));

        using var hideoutDoc = JsonDocument.Parse(raw.Hideout);
        var stations = hideoutDoc.RootElement.GetProperty("data").EnumerateObject()
            .ToDictionary(p => p.Name, p => ParseStation(p.Value, hideoutNames));

        return new Catalog { Items = items, Tasks = tasks, Stations = stations, Traders = traders, Flea = flea, Story = Core.Story.Chapters };
    }

    private static FleaRules ParseFlea(JsonElement f, JsonElement items)
    {
        // An empty list means every currency is allowed. Price fields are then in roubles;
        // otherwise they are in the first allowed currency (Season 2 allows only euros).
        var allowed = Array(f, "allowedCurrencies").Select(c => c.GetString()!).ToList();
        var currency = allowed.Count == 0 || allowed.Contains("RUB") ? "RUB" : allowed[0];
        // Base price is the rate traders pay out at, so flea income stays comparable with trader income.
        double rate = currency switch
        {
            "RUB" => 1,
            "EUR" => items.GetProperty(Catalog.EuroId).GetProperty("basePrice").GetDouble(),
            "USD" => items.GetProperty(Catalog.DollarId).GetProperty("basePrice").GetDouble(),
            _ => throw new InvalidDataException($"Unknown flea market currency '{currency}'."),
        };
        return new FleaRules(f.GetProperty("enabled").GetBoolean(), Int(f, "minPlayerLevel") ?? 1,
            f.GetProperty("sellOfferFeeRate").GetDouble(), f.GetProperty("sellRequirementFeeRate").GetDouble(), currency, rate);
    }

    private static Item ParseItem(JsonElement i, Dictionary<string, string> names, Func<string, string> trader, FleaRules flea)
    {
        // The lowest live offer is what you must match to sell; fall back to the daily average.
        var price = Double(i, "lastLowPrice") ?? Double(i, "avg24hPrice");
        if (price is <= 0) price = null;
        return new Item(
            i.GetProperty("id").GetString()!,
            Translate(names, i.GetProperty("name").GetString()!),
            Translate(names, i.GetProperty("shortName").GetString()!),
            Str(i, "iconLink") ?? "",
            Int(i, "width") ?? 1, Int(i, "height") ?? 1, Double(i, "basePrice") ?? 0,
            Array(i, "types").Select(t => t.GetString()!).ToHashSet(),
            Int(i, "minLevelForFlea") ?? 0,
            price * flea.CurrencyRate,
            DateTimeOffset.TryParse(Str(i, "lastScan"), out var scan) ? scan : null,
            Array(i, "sellToTrader").Select(o => new TraderOffer(
                o.GetProperty("trader").GetString()!, trader(o.GetProperty("trader").GetString()!),
                o.GetProperty("price").GetDouble(), o.GetProperty("currency").GetString()!,
                o.GetProperty("priceRUB").GetDouble())).ToList()) { GridImageLink = Str(i, "gridImageLink"), StackSize = Int(i, "stackMaxSize") ?? 1 };
    }

    private static GameTask ParseTask(JsonElement t, Dictionary<string, string> names, Func<string, string> trader) => new(
        t.GetProperty("id").GetString()!,
        Translate(names, t.GetProperty("name").GetString()!),
        trader(t.GetProperty("trader").GetString()!),
        Int(t, "minPlayerLevel") ?? 0,
        Str(t, "factionName") ?? "Any",
        t.TryGetProperty("kappaRequired", out var k) && k.ValueKind == JsonValueKind.True,
        Str(t, "wikiLink"),
        Array(t, "taskRequirements").Select(r => new TaskPrerequisite(
            r.GetProperty("task").GetString()!, Array(r, "status").Select(s => s.GetString()!).ToHashSet())).ToList(),
        Array(t, "traderRequirements").Where(IsTraderLevel).Select(r => new TraderLevelRequirement(
            r.GetProperty("trader").GetString()!, Int(r, "value") ?? 1)).ToList(),
        Array(t, "traderRequirements").Any(r => !IsTraderLevel(r)) || Array(t, "otherRequirements").Any(),
        Array(t, "objectives").Select(o => new TaskObjective(
            o.GetProperty("id").GetString()!, o.GetProperty("type").GetString()!,
            Translate(names, Str(o, "description") ?? ""), Int(o, "count") ?? 1,
            Bool(o, "optional"), Bool(o, "foundInRaid"), ObjectiveItems(o))).ToList(),
        Array(t, "neededKeys").Select(g => new KeyGroup(Array(g, "keys").Select(x => x.GetString()!).ToList())).ToList());

    private static bool IsTraderLevel(JsonElement r) => Str(r, "requirementType") == "level" && Str(r, "compareMethod") == ">=";

    private static List<string> ObjectiveItems(JsonElement o)
    {
        foreach (var list in new[] { "items", "useAny" })
            if (Array(o, list).Any()) return Array(o, list).Select(x => x.GetString()!).ToList();
        foreach (var single in new[] { "markerItem", "item" })
            if (Str(o, single) is { } id) return [id];
        return [];
    }

    private static Station ParseStation(JsonElement s, Dictionary<string, string> names) => new(
        s.GetProperty("id").GetString()!,
        Translate(names, s.GetProperty("name").GetString()!),
        s.GetProperty("normalizedName").GetString()!,
        Array(s, "levels").Select(l => new StationLevel(
            l.GetProperty("level").GetInt32(),
            Array(l, "itemRequirements").Select(r => new StationItem(
                r.GetProperty("id").GetString()!, r.GetProperty("item").GetString()!, r.GetProperty("count").GetInt32(),
                r.TryGetProperty("attributes", out var a) && Bool(a, "foundInRaid"))).ToList(),
            Array(l, "stationLevelRequirements").Select(r => new StationPrerequisite(
                r.GetProperty("station").GetString()!, r.GetProperty("level").GetInt32())).ToList()))
            .OrderBy(l => l.Level).ToList());

    private static Dictionary<string, string> Strings(byte[] json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("data").EnumerateObject()
            .Where(p => p.Value.ValueKind == JsonValueKind.String)
            .GroupBy(p => p.Name).ToDictionary(g => g.Key, g => g.Last().Value.GetString()!);
    }

    private static string Translate(Dictionary<string, string> names, string key) => names.GetValueOrDefault(key, key);
    private static JsonElement? Prop(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;
    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        Prop(e, name) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray() : [];
    private static string? Str(JsonElement e, string name) => Prop(e, name)?.GetString();
    private static double? Double(JsonElement e, string name) => Prop(e, name)?.GetDouble();
    private static int? Int(JsonElement e, string name) => (int?)Double(e, name);
    private static bool Bool(JsonElement e, string name) => Prop(e, name) is { ValueKind: JsonValueKind.True };
}
