using TarkovConnector.Core;
using static TarkovConnector.Tests.TestData;

namespace TarkovConnector.Tests;

public class AdviceTests
{
    private static readonly PlayerState Trader40 = new() { Level = 40, FleaOpen = true };

    [Fact]
    public void Fee_matches_hand_calculated_value()
    {
        // Listed at base price both exponents are 0: 100000*5% + 100000*5%.
        var c = Catalog([], stations: [new("ic", "Intel", "intelligence-center", [])]);
        Assert.Equal(10_000, SellAdvisor.FleaFee(c, new(), 100_000, 100_000));
        Assert.Equal(7_000, SellAdvisor.FleaFee(c, new PlayerState { HideoutLevels = { ["ic"] = 3 } }, 100_000, 100_000), 6);
        // Ten times base: 10000*5%*4^-1 + 100000*5%*4^1 = 125 + 20000.
        Assert.Equal(20_125, SellAdvisor.FleaFee(c, new(), 10_000, 100_000));
    }

    [Fact]
    public void Flea_wins_only_when_it_beats_the_trader_after_fees()
    {
        var c = Catalog([]);
        Assert.Equal("Flea market", SellAdvisor.Advise(c, Trader40, Item("a", 50_000, 100_000, basePrice: 100_000), Now).Best!.Where);
        Assert.Equal("Therapist", SellAdvisor.Advise(c, Trader40, Item("a", 95_000, 100_000, basePrice: 100_000), Now).Best!.Where);
    }

    [Fact]
    public void Flea_is_skipped_when_locked_banned_or_under_level()
    {
        var c = Catalog([]);
        void TraderWins(PlayerState p, Item i) => Assert.Equal("Therapist", SellAdvisor.Advise(c, p, i, Now).Best!.Where);
        TraderWins(new PlayerState { Level = 40, FleaOpen = false }, Item("a", 1, 100_000));
        TraderWins(Trader40, Item("a", 1, 100_000, types: "noFlea"));
        TraderWins(new PlayerState { Level = 39, FleaOpen = true }, Item("a", 1, 100_000, fleaLevel: 40));
    }

    [Fact]
    public void Old_flea_prices_are_flagged()
    {
        var item = Item("a", 0, 100_000) with { FleaScanned = Now.AddDays(-4) };
        Assert.True(SellAdvisor.Advise(Catalog([]), Trader40, item, Now).Options.Single().Stale);
    }

    [Fact]
    public void Verdicts_follow_need_then_value()
    {
        var c = Catalog([Item("now"), Item("later"), Item("big", 30_000, w: 2, h: 2), Item("small", 15_000), Item("junk", 0)],
            [Task("a", [Give("o", 1, true, "now")]), Task("b", [Give("o2", 1, false, "later")], after: ["a"])]);
        var advisor = new Advisor(c, new PlayerState { MinValuePerSlot = 10_000 }, Now);
        Verdict For(string id, bool fir = true) => advisor.ForItem(c.Items[id], fir).Verdict;
        Assert.Equal(Verdict.Keep, For("now"));
        Assert.Equal(Verdict.Leave, For("now", fir: false));
        Assert.Equal(Verdict.KeepForLater, For("later"));
        Assert.Equal(Verdict.Leave, For("big"));
        Assert.Equal(Verdict.Sell, For("small"));
        Assert.Equal(Verdict.Leave, For("junk"));
    }

    [Fact]
    public void Stash_advice_sells_only_the_spares()
    {
        var c = Catalog([Item("x", 1000)], [Task("a", [Give("o", 2, false, "x")])]);
        var row = new Advisor(c, new PlayerState { Stash = { ["x"] = new(0, 5) } }, Now).ForStash().Single();
        Assert.Equal((3, 3000.0), (row.Spare, row.SpareValue));
    }
}
