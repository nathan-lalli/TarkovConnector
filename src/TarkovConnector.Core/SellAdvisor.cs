namespace TarkovConnector.Core;

/// <param name="NetRub">Roubles you end up with for one item, after any fee.</param>
/// <param name="Unavailable">Why this option can't be used right now, or null if it can.</param>
public sealed record SellOption(string Where, double NetRub, double FeeRub, double Price, string Currency, bool Stale, string? Unavailable);
public sealed record SellAdvice(SellOption? Best, double PerSlot, IReadOnlyList<SellOption> Options);

public static class SellAdvisor
{
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(24);

    public static SellAdvice Advise(Catalog catalog, PlayerState player, Item item, DateTimeOffset now)
    {
        var options = item.SellToTraders
            .Select(o => new SellOption(o.TraderName, o.PriceRub, 0, o.Price, o.Currency, false, null)).ToList();
        if (item.FleaPrice is { } price)
        {
            var fee = FleaFee(catalog, player, item.BasePrice, price);
            options.Add(new SellOption("Flea market", price - fee, fee, price / catalog.Flea.CurrencyRate, catalog.Flea.Currency,
                item.FleaScanned is not { } scanned || now - scanned > StaleAfter, FleaBlocker(catalog.Flea, player, item)));
        }
        options = [.. options.OrderBy(o => o.Unavailable is null ? 0 : 1).ThenByDescending(o => o.NetRub)];
        var best = options.FirstOrDefault(o => o.Unavailable is null && o.NetRub > 0);
        return new SellAdvice(best, (best?.NetRub ?? 0) / item.Slots, options);
    }

    private static string? FleaBlocker(FleaRules flea, PlayerState player, Item item)
    {
        if (!flea.Enabled || !player.FleaOpen) return "flea market is locked";
        if (item.Types.Contains("noFlea")) return "can't be listed on the flea market";
        var level = Math.Max(flea.MinPlayerLevel, item.MinLevelForFlea);
        return player.Level < level ? $"needs level {level}" : null;
    }

    /// <summary>
    /// Listing fee for one item. Formula as used by tarkov.dev, with the 30% discount from Intelligence Center 3
    /// (the Hideout Management skill bonus on top of that is ignored).
    /// </summary>
    public static double FleaFee(Catalog catalog, PlayerState player, double basePrice, double price)
    {
        if (basePrice <= 0 || price <= 0) return 0;
        var offer = Math.Log10(basePrice / price);
        var requirement = Math.Log10(price / basePrice);
        if (price < basePrice) offer = Math.Pow(offer, 1.08);
        else requirement = Math.Pow(requirement, 1.08);
        var fee = Math.Ceiling(basePrice * catalog.Flea.OfferFeeRate * Math.Pow(4, offer)
            + price * catalog.Flea.RequirementFeeRate * Math.Pow(4, requirement));
        var intel = catalog.Stations.Values.FirstOrDefault(s => s.NormalizedName == "intelligence-center");
        return intel is not null && player.HideoutLevels.GetValueOrDefault(intel.Id) >= 3 ? fee * 0.7 : fee;
    }
}
