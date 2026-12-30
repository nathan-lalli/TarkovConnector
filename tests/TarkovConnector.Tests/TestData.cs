using System.Text;
using TarkovConnector.Core;

namespace TarkovConnector.Tests;

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 30, 18, 0, 0, TimeSpan.Zero);

    public static Item Item(string id, double trader = 1000, double? flea = null, int w = 1, int h = 1, double basePrice = 2000, int fleaLevel = 0, params string[] types) =>
        new(id, id, id, "", w, h, basePrice, types.ToHashSet(), fleaLevel, flea, Now,
            trader > 0 ? [new TraderOffer("t", "Therapist", trader, "RUB", trader)] : []);

    public static TaskObjective Give(string id, int count, bool fir, params string[] items) => new(id, "giveItem", id, count, false, fir, items);

    public static GameTask Task(string id, TaskObjective[] objectives, string[]? after = null, int level = 0, string faction = "Any", string status = "complete", string[]? keys = null, int traderLevel = 1, bool unverified = false) =>
        new(id, id, "Prapor", level, faction, false, null,
            (after ?? []).Select(a => new TaskPrerequisite(a, new HashSet<string> { status })).ToList(),
            [new TraderLevelRequirement("t", traderLevel)], unverified, objectives,
            keys is null ? [] : [new KeyGroup(keys)]);

    public static Catalog Catalog(Item[] items, GameTask[]? tasks = null, Station[]? stations = null, FleaRules? flea = null) => new()
    {
        Items = items.ToDictionary(i => i.Id),
        Tasks = (tasks ?? []).ToDictionary(t => t.Id),
        Stations = (stations ?? []).ToDictionary(s => s.Id),
        Traders = new Dictionary<string, Trader>(),
        Flea = flea ?? new FleaRules(true, 15, 0.05, 0.05, "RUB", 1),
    };

    public static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}
