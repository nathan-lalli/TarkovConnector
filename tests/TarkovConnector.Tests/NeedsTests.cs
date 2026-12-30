using TarkovConnector.Core;
using static TarkovConnector.Tests.TestData;

namespace TarkovConnector.Tests;

public class NeedsTests
{
    private static NeedsReport Build(Catalog c, PlayerState p) => NeedsEngine.Build(c, p, i => i.SellToTraders.Sum(o => o.PriceRub));

    [Fact]
    public void Non_fir_stock_does_not_satisfy_a_fir_need()
    {
        var c = Catalog([Item("gpu")], [Task("a", [Give("o", 2, true, "gpu")])]);
        var need = Build(c, new PlayerState { Stash = { ["gpu"] = new(1, 5) } }).Needs.Single();
        Assert.Equal(1, need.Missing);
    }

    [Fact]
    public void Non_fir_stock_is_used_first_for_ordinary_needs()
    {
        var c = Catalog([Item("bolt")], [Task("a", [Give("o1", 2, false, "bolt")]), Task("b", [Give("o2", 1, true, "bolt")], after: ["a"])]);
        var r = Build(c, new PlayerState { Stash = { ["bolt"] = new(1, 2) } });
        Assert.All(r.Needs, n => Assert.Equal(0, n.Missing));
        Assert.Equal(new StashCount(1, 2), r.Reserved["bolt"]);
    }

    [Fact]
    public void Flexible_needs_spend_the_cheapest_item()
    {
        var c = Catalog([Item("ledx", 900_000), Item("bandage", 100)], [Task("a", [Give("o", 1, false, "ledx", "bandage")])]);
        var r = Build(c, new PlayerState { Stash = { ["ledx"] = new(1, 0), ["bandage"] = new(0, 1) } });
        Assert.Equal(["bandage"], r.Reserved.Keys);
    }

    [Fact]
    public void Find_objective_paired_with_hand_in_counts_once()
    {
        var find = new TaskObjective("f", "findItem", "f", 1, false, true, ["gpu"]);
        Assert.Single(Build(Catalog([Item("gpu")], [Task("a", [find, Give("o", 1, true, "gpu")])]), new()).Needs);
        Assert.Single(Build(Catalog([Item("gpu")], [Task("a", [find])]), new()).Needs);
    }

    [Fact]
    public void Sell_objectives_and_currency_are_not_loot_needs()
    {
        var sell = new TaskObjective("s", "sellItem", "s", 50, false, false, ["gpu"]);
        Assert.Empty(Build(Catalog([Item("gpu")], [Task("a", [sell, Give("o", 5, false, Core.Catalog.RoubleId)])]), new()).Needs);
    }

    [Fact]
    public void Progress_completion_and_faction_remove_needs()
    {
        var c = Catalog([Item("x")], [Task("a", [Give("o", 3, false, "x")]), Task("b", [Give("o2", 1, false, "x")], faction: "BEAR")]);
        Assert.Equal(1, Build(c, new PlayerState { Faction = "USEC", ObjectiveProgress = { ["o"] = 2 } }).Needs.Single().Missing);
        Assert.Empty(Build(c, new PlayerState { Faction = "USEC", CompletedTasks = ["a"] }).Needs);
    }

    [Theory]
    [InlineData("complete", 1, false)]
    [InlineData("active", 1, true)]
    [InlineData("complete", 5, true)]
    public void Task_opens_when_its_gates_are_met(string status, int level, bool open)
    {
        var c = Catalog([], [Task("a", []), Task("b", [], after: ["a"], status: status, level: status == "complete" ? 5 : 0)]);
        var p = new PlayerState { Level = level };
        if (level == 5) p.CompletedTasks.Add("a");
        Assert.Equal(open ? Gate.Open : Gate.Locked, NeedsEngine.GateFor(c, p, c.Tasks["b"]));
    }

    [Fact]
    public void Uncheckable_gates_are_unknown_until_the_player_starts_the_task()
    {
        var c = Catalog([], [Task("a", [], unverified: true), Task("b", [], after: ["a"], status: "active"), Task("t", [], traderLevel: 2)]);
        var p = new PlayerState();
        Assert.Equal(Gate.Unknown, NeedsEngine.GateFor(c, p, c.Tasks["a"]));
        Assert.Equal(Gate.Unknown, NeedsEngine.GateFor(c, p, c.Tasks["b"]));
        Assert.Equal(Gate.Locked, NeedsEngine.GateFor(c, p, c.Tasks["t"]));
        p.TraderLevels["t"] = 2;
        p.StartTask(c, "a");
        Assert.Equal(Gate.Active, NeedsEngine.GateFor(c, p, c.Tasks["a"]));
        Assert.Equal(Gate.Open, NeedsEngine.GateFor(c, p, c.Tasks["b"]));
        Assert.Equal(Gate.Open, NeedsEngine.GateFor(c, p, c.Tasks["t"]));
    }

    [Fact]
    public void Starting_a_task_completes_what_came_before_it()
    {
        var c = Catalog([], [Task("a", []), Task("b", [], after: ["a"])]);
        var p = new PlayerState { CompletedTasks = ["b"] };
        p.StartTask(c, "b");
        Assert.Equal(["a"], p.CompletedTasks);
        Assert.Equal(["b"], p.ActiveTasks);
        p.CompleteTask(c, "b");
        Assert.Empty(p.ActiveTasks);
    }

    [Fact]
    public void Completing_and_reopening_cascade_along_the_chain()
    {
        var c = Catalog([], [Task("a", []), Task("b", [], after: ["a"]), Task("c", [], after: ["b"]), Task("z", [])]);
        var p = new PlayerState();
        p.CompleteTask(c, "c");
        Assert.Equal(["a", "b", "c"], p.CompletedTasks.Order());
        p.ReopenTask(c, "b");
        Assert.Equal(["a"], p.CompletedTasks);
    }

    [Fact]
    public void One_key_covers_every_task_that_needs_it()
    {
        var c = Catalog([Item("key")], [Task("a", [], keys: ["key"]), Task("b", [], keys: ["key"])]);
        var r = Build(c, new PlayerState { Stash = { ["key"] = new(0, 2) } });
        Assert.All(r.Needs, n => Assert.Equal(0, n.Missing));
        Assert.Equal(1, r.Reserved["key"].Total);
    }

    [Fact]
    public void Hideout_opens_only_the_next_buildable_level()
    {
        Station vents = new("vents", "Vents", "vents", [new(1, [], [])]);
        Station gen = new("gen", "Generator", "generator",
            [new(1, [new("i1", "x", 1, false)], [new("vents", 1)]), new(2, [new("i2", "x", 4, false)], [])]);
        var c = Catalog([Item("x")], stations: [vents, gen]);
        Assert.All(Build(c, new()).Needs, n => Assert.False(n.Now));
        Assert.Equal([true, false], Build(c, new PlayerState { HideoutLevels = { ["vents"] = 1 } }).Needs.Select(n => n.Now));
        Assert.Empty(Build(c, new PlayerState { RefsBuilders = true }).Needs);
    }
}
