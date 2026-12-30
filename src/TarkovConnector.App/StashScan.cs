using TarkovConnector.Core;
using TarkovConnector.Vision;

namespace TarkovConnector.App;

/// <summary>Collects pages of the game's item search until the player checks them and saves them as their stash.</summary>
public sealed class StashScan
{
    /// <param name="Key">Shared by tiles that look like the same thing, so the player only has to name them once.</param>
    private sealed record Entry(int Id, string Key, PageTile Tile, string? ItemId, int? Count, bool Skipped);

    private readonly Lock _lock = new();
    private readonly List<List<Entry>> _pages = [];
    private GameMode _mode;
    private int _revision, _nextId;

    public sealed record Added(int Page, bool Again, int Items, int Unsure);
    /// <param name="Candidates">What it could be, most likely first.</param>
    public sealed record Question(string Key, int Tiles, IReadOnlyList<byte[]> Pictures, IReadOnlyList<string> Candidates);
    public sealed record CountQuestion(int Id, string ItemId, byte[] Picture);
    public sealed record State(
        int Revision, GameMode Mode, int Pages, IReadOnlyDictionary<string, StashCount> Items,
        IReadOnlyList<Question> Unsure, IReadOnlyList<CountQuestion> UnreadCounts);

    /// <param name="ignored">Items the stash list leaves out.</param>
    public Added Add(GameMode mode, IReadOnlyList<PageTile> tiles, Func<string, bool> ignored)
    {
        lock (_lock)
        {
            if (mode != _mode) { _pages.Clear(); _mode = mode; }
            var page = tiles.Where(t => !(t.Certain && ignored(t.Best[0]))).Select(t =>
            {
                var id = _nextId++;
                // With nothing to go on, each tile is its own question.
                var key = t.Best.Count > 0 ? $"{t.Best[0]}-{t.Width}x{t.Height}" : $"tile-{id}";
                // Answers already given apply to later pages too.
                var known = t.Certain ? null : _pages.SelectMany(p => p).FirstOrDefault(e => !e.Tile.Certain && e.Key == key);
                return new Entry(id, key, t, t.Certain ? t.Best[0] : known?.ItemId, t.Count, known?.Skipped ?? false);
            }).ToList();
            var same = _pages.FindIndex(p => IsSamePage(p, page));
            if (same >= 0) _pages[same] = page; else _pages.Add(page);
            _revision++;
            return new Added(same >= 0 ? same + 1 : _pages.Count, same >= 0, page.Count, page.Count(e => e is { ItemId: null, Skipped: false } or { Count: null }));
        }
    }

    /// <summary>Pressing the key twice on one page must not count its items twice.</summary>
    private static bool IsSamePage(List<Entry> a, List<Entry> b)
    {
        static (int, int, int, int, string?, int?) Look(Entry e) =>
            (e.Tile.Column, e.Tile.Row, e.Tile.Width, e.Tile.Height, e.Tile.Best.FirstOrDefault(), e.Tile.Count);
        if (a.Count == 0 || b.Count == 0) return a.Count == b.Count;
        return a.Select(Look).Intersect(b.Select(Look)).Count() >= .9 * Math.Max(a.Count, b.Count);
    }

    /// <param name="itemId">What the tiles are, or null to leave them out.</param>
    public void Answer(string key, string? itemId) => Change(e => e.Key == key && !e.Tile.Certain,
        // A stack size is only read for items known to stack, so a newly named item counts as one unless it was.
        e => e with { ItemId = itemId, Skipped = itemId is null, Count = e.Count ?? 1 });

    public void AnswerCount(int id, int count) => Change(e => e.Id == id, e => e with { Count = count, Skipped = count == 0 });

    private void Change(Func<Entry, bool> which, Func<Entry, Entry> change)
    {
        lock (_lock)
        {
            foreach (var page in _pages)
                for (var i = 0; i < page.Count; i++) if (which(page[i])) page[i] = change(page[i]);
            _revision++;
        }
    }

    public void Clear() { lock (_lock) { _pages.Clear(); _revision++; } }

    public State Current
    {
        get
        {
            lock (_lock)
            {
                var all = _pages.SelectMany(p => p).Where(e => !e.Skipped).ToList();
                return new State(_revision, _mode, _pages.Count,
                    all.Where(e => e is { ItemId: not null, Count: not null }).GroupBy(e => e.ItemId!).ToDictionary(g => g.Key, g => new StashCount(
                        g.Where(e => e.Tile.FoundInRaid).Sum(e => e.Count!.Value), g.Where(e => !e.Tile.FoundInRaid).Sum(e => e.Count!.Value))),
                    [.. all.Where(e => e.ItemId is null).GroupBy(e => e.Key).Select(g => new Question(g.Key, g.Count(), [.. g.Select(e => e.Tile.Picture!)], g.First().Tile.Best))],
                    [.. all.Where(e => e is { ItemId: not null, Count: null }).Select(e => new CountQuestion(e.Id, e.ItemId!, e.Tile.Picture!))]);
            }
        }
    }
}
