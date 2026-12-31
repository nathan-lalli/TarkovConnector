using System.Text.Json.Serialization;

namespace TarkovConnector.Core;

/// <summary>What an item is mostly used for, so players can choose which kinds they sell.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ItemKind>))]
public enum ItemKind { Loot, WeaponParts, Weapons, Gear, Ammo, MedsAndFood, Keys, Cases }

public sealed record SellRow(Item Item, StashCount Count, SellOption Best, double Total);
public sealed record SellGroup(string Where, double Total, IReadOnlyList<SellRow> Rows);
/// <summary>Spare items of one kind that somebody would buy.</summary>
public sealed record KindTotal(ItemKind Kind, bool Selling, int Items, double Total);
/// <param name="Groups">Who to sell to, the most valuable first.</param>
/// <param name="Kept">Spare items the player chose never to sell.</param>
/// <param name="Unsellable">Spare items of the chosen kinds that no trader accepts, not even for nothing.</param>
public sealed record SellList(IReadOnlyList<SellGroup> Groups, IReadOnlyList<KindTotal> Kinds, IReadOnlyList<Item> Kept, IReadOnlyList<Unsellable> Unsellable);
public sealed record Unsellable(Item Item, int Count);

public static class StashLists
{
    public static ItemKind KindOf(Item item)
    {
        bool Is(params string[] types) => types.Any(item.Types.Contains);
        // The first match wins: an ammo case is also barter loot, and a grenade is also ammo.
        return Is("container") ? ItemKind.Cases
            : Is("keys") ? ItemKind.Keys
            : Is("gun") ? ItemKind.Weapons
            : Is("ammo", "ammoBox", "grenade") ? ItemKind.Ammo
            : Is("meds", "injectors", "provisions") ? ItemKind.MedsAndFood
            : Is("wearable", "armor", "armorPlate", "rig", "backpack", "helmet", "glasses", "headphones") ? ItemKind.Gear
            : Is("mods", "suppressor", "pistolGrip") ? ItemKind.WeaponParts
            : ItemKind.Loot;
    }

    /// <summary>The best buyer. Fence takes some items without paying, which still frees the space.</summary>
    private static SellOption? Buyer(StashAdvice a) => a.Sell.Best
        ?? a.Sell.Options.Where(o => o.Unavailable is null && o.NetRub == 0).OrderBy(o => o.Where == "Fence" ? 0 : 1).FirstOrDefault();

    public static SellList ForSale(PlayerState player, IReadOnlyList<StashAdvice> stash)
    {
        var spare = stash.Where(a => a.Spare > 0).ToList();
        var offered = spare.Where(a => !player.NeverSell.Contains(a.Item.Id)).ToList();
        var selling = offered.Where(a => player.SellKinds.Contains(KindOf(a.Item))).ToList();
        return new SellList(
            [.. selling.Where(a => Buyer(a) is not null).GroupBy(a => Buyer(a)!.Where)
                .Select(g => new SellGroup(g.Key, g.Sum(a => a.SpareValue), [.. g.OrderByDescending(a => a.SpareValue).Select(a => new SellRow(a.Item,
                    new StashCount(a.Owned.FoundInRaid - a.Reserved.FoundInRaid, a.Owned.Other - a.Reserved.Other), Buyer(a)!, a.SpareValue))]))
                .OrderByDescending(g => g.Total)],
            [.. Enum.GetValues<ItemKind>().Select(k => (Kind: k, Of: offered.Where(a => Buyer(a) is not null && KindOf(a.Item) == k).ToList()))
                .Select(x => new KindTotal(x.Kind, player.SellKinds.Contains(x.Kind), x.Of.Sum(a => a.Spare), x.Of.Sum(a => a.SpareValue)))],
            [.. spare.Where(a => player.NeverSell.Contains(a.Item.Id)).Select(a => a.Item)],
            [.. selling.Where(a => Buyer(a) is null).Select(a => new Unsellable(a.Item, a.Spare))]);
    }

    /// <summary>Takes items out of the stash. Changes nothing and returns false if they aren't all there.</summary>
    public static bool Remove(PlayerState player, IReadOnlyDictionary<string, StashCount> items)
    {
        if (items.Count == 0 || items.Any(i => i.Value is not { FoundInRaid: >= 0, Other: >= 0, Total: > 0 }
            || !player.Stash.TryGetValue(i.Key, out var have) || have.FoundInRaid < i.Value.FoundInRaid || have.Other < i.Value.Other)) return false;
        foreach (var (id, count) in items)
        {
            var left = new StashCount(player.Stash[id].FoundInRaid - count.FoundInRaid, player.Stash[id].Other - count.Other);
            if (left.Total == 0) player.Stash.Remove(id); else player.Stash[id] = left;
        }
        return true;
    }

    /// <summary>Records items as given to a trader and takes them out of the stash, or returns false and changes nothing.</summary>
    public static bool HandIn(Catalog catalog, PlayerState player, string objectiveId, IReadOnlyDictionary<string, StashCount> items)
    {
        var objective = catalog.Tasks.Values.Where(t => !player.CompletedTasks.Contains(t.Id)).SelectMany(t => t.Objectives)
            .Concat(Story.Needs(catalog, player).Select(n => n.Objective).OfType<TaskObjective>())
            .FirstOrDefault(o => o.Id == objectiveId && o.Type == "giveItem");
        if (objective is null || items.Any(i => i.Value is null || !objective.ItemIds.Contains(i.Key)
            || (objective.FoundInRaid && i.Value.Other > 0))) return false;
        var done = player.ObjectiveProgress.GetValueOrDefault(objectiveId) + items.Values.Sum(c => (long)c.Total);
        if (done > objective.Count || !Remove(player, items)) return false;
        player.ObjectiveProgress[objectiveId] = (int)done;
        return true;
    }
}
