namespace TarkovConnector.Core;

public enum Verdict { Keep, KeepForLater, Sell, Leave }

public sealed record ItemAdvice(Item Item, Verdict Verdict, string Summary, SellAdvice Sell, IReadOnlyList<Need> Needs, StashCount Owned);
public sealed record StashAdvice(Item Item, StashCount Owned, StashCount Reserved, int Spare, SellAdvice Sell, double SpareValue);

/// <summary>Combines needs and prices into advice for one player at one moment.</summary>
public sealed class Advisor
{
    private readonly Catalog _catalog;
    private readonly PlayerState _player;
    private readonly DateTimeOffset _now;
    public NeedsReport Needs { get; }

    public Advisor(Catalog catalog, PlayerState player, DateTimeOffset now)
    {
        (_catalog, _player, _now) = (catalog, player, now);
        Needs = NeedsEngine.Build(catalog, player, i => Sell(i).Best?.NetRub ?? 0);
    }

    private SellAdvice Sell(Item item) => SellAdvisor.Advise(_catalog, _player, item, _now);

    /// <summary>What to do with one more of this item, e.g. one you just found in raid.</summary>
    public ItemAdvice ForItem(Item item, bool foundInRaid)
    {
        var sell = Sell(item);
        var needs = Needs.For(item.Id).ToList();
        var usable = needs.Where(n => n.Missing > 0 && (foundInRaid || !n.FoundInRaid)).ToList();
        var best = usable.FirstOrDefault(); // Needs are ordered most available first.
        var (verdict, summary) =
            best is { Now: true } ? (Verdict.Keep, $"Needed now: {best.Source} ({best.Missing} to go)")
            : best is { Gate: Gate.Unknown } ? (Verdict.KeepForLater, $"May be needed now: {best.Source} ({best.Missing} to go)")
            : best is not null ? (Verdict.KeepForLater, $"Needed later: {best.Source} ({best.Missing} to go)")
            : sell.Best is { } s && sell.PerSlot >= _player.MinValuePerSlot ? (Verdict.Sell, $"Sell to {s.Where}")
            : (Verdict.Leave, sell.Best is null ? "Nobody buys this" : "Below your value-per-slot minimum");
        return new ItemAdvice(item, verdict, summary, sell, needs, _player.Stash.GetValueOrDefault(item.Id, new StashCount(0, 0)));
    }

    /// <summary>Every stash item, with how many are spare and where to sell them. Most valuable spares first.</summary>
    public IReadOnlyList<StashAdvice> ForStash() => _player.Stash
        .Where(s => s.Value.Total > 0 && _catalog.Items.ContainsKey(s.Key))
        .Select(s =>
        {
            var item = _catalog.Items[s.Key];
            var reserved = Needs.Reserved.GetValueOrDefault(s.Key, new StashCount(0, 0));
            var spare = s.Value.Total - reserved.Total;
            var sell = Sell(item);
            return new StashAdvice(item, s.Value, reserved, spare, sell, spare * (sell.Best?.NetRub ?? 0));
        })
        .OrderByDescending(a => a.SpareValue).ThenBy(a => a.Item.Name, StringComparer.Ordinal).ToList();
}
