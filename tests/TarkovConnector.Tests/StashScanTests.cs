using TarkovConnector.App;
using TarkovConnector.Core;
using TarkovConnector.Vision;

namespace TarkovConnector.Tests;

public sealed class StashScanTests
{
    private readonly StashScan _scan = new();
    private static PageTile Tile(int column, string? id, bool certain = true, bool fir = false, int? count = 1) =>
        new(column, 0, 1, 1, id is null ? [] : [id, "other"], certain, fir, count, 1, certain && count is not null ? null : [1]);
    private StashScan.Added Add(params PageTile[] tiles) => _scan.Add(GameMode.Seasonal, tiles, id => id == "money");

    [Fact]
    public void Adds_up_pages_by_found_in_raid_and_leaves_out_money()
    {
        Add(Tile(0, "ammo", count: 80), Tile(1, "bolts", fir: true), Tile(2, "money", count: null));
        Assert.Equal(new StashScan.Added(2, false, 2, 0), Add(Tile(0, "ammo", count: 20), Tile(1, "bolts")));
        Assert.Equal(new StashCount(0, 100), _scan.Current.Items["ammo"]);
        Assert.Equal(new StashCount(1, 1), _scan.Current.Items["bolts"]);
        Assert.Empty(_scan.Current.UnreadCounts);
    }

    [Fact]
    public void Reading_a_page_twice_counts_it_once()
    {
        Add(Tile(0, "ammo", count: 80));
        Add(Tile(0, "ammo", count: 60));
        Assert.Equal(new StashScan.Added(1, true, 1, 0), Add(Tile(0, "ammo", count: 80)));
        Assert.Equal(140, _scan.Current.Items["ammo"].Total);
    }

    [Fact]
    public void One_answer_covers_every_look_alike_even_on_later_pages()
    {
        Add(Tile(0, "guess", certain: false), Tile(1, "guess", certain: false), Tile(2, null, certain: false));
        Assert.Empty(_scan.Current.Items);
        Assert.Equal([2, 1], _scan.Current.Unsure.Select(q => q.Tiles));
        _scan.Answer(_scan.Current.Unsure[0].Key, "right");
        _scan.Answer(_scan.Current.Unsure[0].Key, null);
        Add(Tile(5, "guess", certain: false));
        Assert.Equal(3, _scan.Current.Items["right"].Total);
        Assert.Empty(_scan.Current.Unsure);
    }

    [Fact]
    public void An_unreadable_stack_waits_for_its_number()
    {
        Add(Tile(0, "ammo", count: null), Tile(1, "ammo", count: 10));
        Assert.Equal(10, _scan.Current.Items["ammo"].Total);
        _scan.AnswerCount(_scan.Current.UnreadCounts.Single().Id, 50);
        Assert.Equal(60, _scan.Current.Items["ammo"].Total);
        Assert.Empty(_scan.Current.UnreadCounts);
    }

    [Fact]
    public void Another_mode_starts_over()
    {
        Add(Tile(0, "ammo"));
        _scan.Add(GameMode.Pve, [Tile(0, "bolts")], _ => false);
        Assert.Equal(["bolts"], _scan.Current.Items.Keys);
    }
}
