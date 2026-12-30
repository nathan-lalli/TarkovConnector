using TarkovConnector.Core;
using static TarkovConnector.Tests.TestData;

namespace TarkovConnector.Tests;

public class StashListTests
{
    private static SellList Sell(Catalog c, PlayerState p) => StashLists.ForSale(p, new Advisor(c, p, Now).ForStash());

    [Theory]
    [InlineData(ItemKind.Cases, "barter", "container")]
    [InlineData(ItemKind.Ammo, "ammo", "barter", "noFlea")]
    [InlineData(ItemKind.Weapons, "gun", "wearable")]
    [InlineData(ItemKind.MedsAndFood, "meds", "provisions")]
    [InlineData(ItemKind.Gear, "armor", "wearable")]
    [InlineData(ItemKind.WeaponParts, "mods")]
    [InlineData(ItemKind.Keys, "keys", "noFlea")]
    [InlineData(ItemKind.Loot, "barter")]
    public void Items_are_sorted_by_use(ItemKind kind, params string[] types) => Assert.Equal(kind, StashLists.KindOf(Item("x", types: types)));

    [Fact]
    public void Sell_list_groups_spares_by_buyer_and_leaves_out_what_is_needed_or_used()
    {
        var c = Catalog([Item("bolt", 1000, types: "barter"), Item("gpu", 50_000, 300_000, basePrice: 200_000, types: "barter"), Item("case", 900_000, types: "container"), Item("junk", 0)],
            [Task("a", [Give("o", 2, true, "bolt")])]);
        var p = new PlayerState { Level = 40, FleaOpen = true, Stash = { ["bolt"] = new(3, 4), ["gpu"] = new(1, 0), ["case"] = new(0, 1), ["junk"] = new(0, 2) } };
        var list = Sell(c, p);
        Assert.Equal(["Flea market", "Therapist"], list.Groups.Select(g => g.Where));
        Assert.Equal(new StashCount(1, 4), list.Groups[1].Rows.Single().Count);
        Assert.Equal(5000, list.Groups[1].Total);
        Assert.Equal(new Unsellable(c.Items["junk"], 2), list.Unsellable.Single());
        Assert.Equal(new KindTotal(ItemKind.Cases, false, 1, 900_000), list.Kinds.Single(k => k.Kind == ItemKind.Cases));

        p.SellKinds.Add(ItemKind.Cases);
        p.NeverSell.Add("gpu");
        list = Sell(c, p);
        Assert.Equal(["case", "bolt"], list.Groups.Single().Rows.Select(r => r.Item.Id));
        Assert.Equal(["gpu"], list.Kept.Select(i => i.Id));
    }

    [Fact]
    public void Fence_gets_what_nobody_pays_for()
    {
        var free = Item("key", 0) with { SellToTraders = [new("s", "Skier", 0, "RUB", 0), new("f", "Fence", 0, "RUB", 0)] };
        var list = Sell(Catalog([free]), new PlayerState { Stash = { ["key"] = new(0, 2) } });
        Assert.Equal(("Fence", 0.0), (list.Groups.Single().Where, list.Groups.Single().Total));
        Assert.Empty(list.Unsellable);
    }

    [Fact]
    public void Handing_in_moves_items_from_the_stash_to_the_task()
    {
        var c = Catalog([Item("bolt"), Item("nut")], [Task("a", [Give("o", 3, true, "bolt")])]);
        var p = new PlayerState { Stash = { ["bolt"] = new(2, 5), ["nut"] = new(9, 0) } };
        var held = new Advisor(c, p, Now).Needs.Needs.Single().Held;
        Assert.Equal(new StashCount(2, 0), held["bolt"]);

        Assert.False(StashLists.HandIn(c, p, "o", new Dictionary<string, StashCount> { ["bolt"] = new(0, 1) })); // Not found in raid.
        Assert.False(StashLists.HandIn(c, p, "o", new Dictionary<string, StashCount> { ["nut"] = new(1, 0) }));
        Assert.True(StashLists.HandIn(c, p, "o", held));
        Assert.False(StashLists.HandIn(c, p, "o", held)); // A second click finds nothing to take.
        Assert.Equal(new StashCount(0, 5), p.Stash["bolt"]);
        Assert.Equal(1, new Advisor(c, p, Now).Needs.Needs.Single().Missing);
    }

    [Fact]
    public void Removing_more_than_there_is_changes_nothing()
    {
        var p = new PlayerState { Stash = { ["a"] = new(1, 0), ["b"] = new(0, 1) } };
        Assert.False(StashLists.Remove(p, new Dictionary<string, StashCount> { ["a"] = new(1, 0), ["b"] = new(0, 2) }));
        Assert.False(StashLists.Remove(p, new Dictionary<string, StashCount> { ["a"] = new(2, -1) }));
        Assert.Equal(2, p.Stash.Count);
        Assert.True(StashLists.Remove(p, new Dictionary<string, StashCount> { ["a"] = new(1, 0) }));
        Assert.Equal(["b"], p.Stash.Keys);
    }

    [Fact]
    public void One_key_is_shown_for_every_task_that_needs_it()
    {
        var c = Catalog([Item("key")], [Task("a", [], keys: ["key"]), Task("b", [], keys: ["key"])]);
        var needs = new Advisor(c, new PlayerState { Stash = { ["key"] = new(0, 1) } }, Now).Needs.Needs;
        Assert.All(needs, n => Assert.Equal(1, n.Held["key"].Total));
    }

    [Fact]
    public async Task Sell_choices_are_saved()
    {
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var store = new PlayerStateStore(dir);
            await store.SaveAsync(GameMode.Pve, new PlayerState { SellKinds = [ItemKind.Ammo], NeverSell = ["x"] });
            Assert.Equal([ItemKind.Ammo], store.Load(GameMode.Pve).SellKinds);
            Assert.Equal(["x"], store.Load(GameMode.Pve).NeverSell);
        }
        finally { Directory.Delete(dir, true); }
    }
}
