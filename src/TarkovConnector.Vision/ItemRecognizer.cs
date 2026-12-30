using System.Numerics.Tensors;
using TarkovConnector.Core;

namespace TarkovConnector.Vision;

/// <param name="Confident">False when the match is poor, or weak with another item nearly as good.</param>
/// <param name="Clear">False when something such as a tooltip may be covering the item, so another look could do better.</param>
/// <param name="Alternatives">Next best items, best first.</param>
public sealed record FoundItem(
    string ItemId, int Left, int Top, int Width, int Height, float Score, bool Confident, bool Clear, IReadOnlyList<string> Alternatives, bool FoundInRaid);

/// <param name="Best">The most likely items, best first. Empty if nothing resembles it.</param>
/// <param name="Certain">Whether the first of them can be trusted.</param>
/// <param name="Count">Stack size, or null if there is a number that couldn't be read.</param>
/// <param name="Picture">A PNG of the tile, for the player to check. Only there when something is uncertain.</param>
public sealed record PageTile(
    int Column, int Row, int Width, int Height, IReadOnlyList<string> Best, bool Certain, bool FoundInRaid, int? Count, float Score, byte[]? Picture);

/// <summary>Where a scan was aimed, and the item found there, if one was recognised.</summary>
public sealed class Located
{
    public FoundItem? Item { get; }
    internal Raster Image { get; }
    internal (int X, int Y) Grid { get; }
    internal int X { get; }
    internal int Y { get; }

    internal Located(FoundItem? item, Raster image, (int X, int Y) grid, int x, int y) =>
        (Item, Image, Grid, X, Y) = (item, image, grid, x, y);
}

/// <summary>Recognises inventory tiles by comparing their artwork and printed name with tarkov.dev's reference images.</summary>
public sealed class ItemRecognizer
{
    private const float LabelShare = .6f, IconFloor = .3f, IconAlone = .65f;
    /// <summary>The most that trying other label positions is taken to improve a match.</summary>
    private const float LabelNudgeGain = .4f;
    private const int Finalists = 10, Listed = 4;
    private const float Minimum = .45f, Sure = .6f, SureLead = .08f, SureInGrid = .58f, Clear = .65f, LeadCounts = .6f, ClearLead = .012f;

    private sealed record Group(int W, int H, string[] Ids, float[] Icons, float[] Labels)
    {
        public int IconLength => Tile.IconCell * W * Tile.IconCell * H * 3;
    }
    private readonly record struct Match(float Score, int X, int Y, Group Group, (string Id, float Score)[] Best);

    private readonly List<Group> _groups;
    private readonly Dictionary<string, Item> _items;
    private readonly (string Id, float[] Label)[] _guns;
    public int ItemCount { get; }

    /// <param name="images">Encoded reference image by item ID. Items without one can't be recognised.</param>
    public ItemRecognizer(IReadOnlyCollection<Item> items, Func<string, byte[]?> images)
    {
        var references = items.Where(i => !i.IsPreset).AsParallel().AsOrdered().SelectMany(i => References(i, images(i.Id))).ToList();
        _items = items.ToDictionary(i => i.Id);
        _guns = [.. references.Where(r => _items[r.Id].IsGun).DistinctBy(r => r.Id).Select(r => (r.Id, r.Label))];
        ItemCount = references.Select(r => r.Id).Distinct().Count();
        _groups = references.GroupBy(r => (r.W, r.H)).Select(g => new Group(g.Key.W, g.Key.H,
            [.. g.Select(r => r.Id)], [.. g.SelectMany(r => r.Icon)], [.. g.SelectMany(r => r.Label)])).ToList();
    }

    private static IEnumerable<(int W, int H, string Id, float[] Icon, float[] Label)> References(Item item, byte[]? encoded)
    {
        var (w, h) = (item.Width, item.Height);
        if (encoded is null || Raster.Decode(encoded) is not { } image
            || Math.Abs(image.Width - (Tile.Cell * w + 1)) > 2 || Math.Abs(image.Height - (Tile.Cell * h + 1)) > 2) yield break;
        var label = Tile.Label(image, Tile.Cell * w, 0);
        var art = Tile.Icon(image, 0, 0, w, h);
        yield return (w, h, item.Id, art, label);
        // The game cuts off the end of a name that doesn't fit, but the reference image cuts off its start.
        if (item.ShortName.Length * 6.2 > Tile.Cell * w - 8)
            foreach (var cut in (int[])[4, 8, 12]) yield return (w, h, item.Id, art, Tile.Label(image, Tile.Cell * w - cut, 0));
        if (w == h) yield break;
        var turned = image.RotateClockwise();
        var icon = Tile.Icon(turned, 0, 0, h, w);
        yield return (h, w, item.Id, icon, label);
        // A name too long for the narrower tile loses its end, so also try the part of the label where it starts.
        var length = (int)(item.ShortName.Length * 6.2);
        if (h == 1 && length > Tile.LabelWidth - 4)
            for (var nudge = -3; nudge <= 3; nudge += 3)
                if (Tile.Cell * w - length + nudge + Tile.LabelWidth is var right && right < Tile.Cell * w)
                    yield return (h, w, item.Id, icon, Tile.Label(image, right, 0));
    }

    /// <summary>The interface scales with height, and is centred on screens wider than 16:9.</summary>
    private static (Raster Image, double Scale) ToStandardSize(Raster screen)
    {
        var scale = 1080.0 / screen.Height;
        return (screen.Height == 1080 ? screen
            : screen.Resize(0, 0, screen.Width, screen.Height, (int)Math.Round(screen.Width * scale), 1080), scale);
    }

    /// <summary>Reads a whole page of the game's item search window.</summary>
    /// <returns>Every item on the page, or null unless the pointer is on the bar with that window's page arrows.</returns>
    public IReadOnlyList<PageTile>? ReadSearchPage(Raster screen, double cursorX, double cursorY)
    {
        var (image, scale) = ToStandardSize(screen);
        if (SearchWindow.FindGrid(image, (int)(cursorX * scale), (int)(cursorY * scale)) is not { } grid) return null;
        var borders = new SearchWindow.Borders(image, grid);
        const int cells = SearchWindow.Cells;
        var spots = from row in Enumerable.Range(0, cells) from column in Enumerable.Range(0, cells) select (Column: column, Row: row);
        var candidates = spots.AsParallel().SelectMany(s =>
        {
            var found = new List<Candidate>();
            var (x, y) = (grid.X + s.Column * Tile.Cell, grid.Y + s.Row * Tile.Cell);
            for (var h = 1; h <= Math.Min(cells - s.Row, MostCells); h++)
                for (var w = 1; w <= Math.Min(cells - s.Column, MostCells); w++)
                {
                    var fit = borders.Fit(s.Column, s.Row, w, h);
                    if (fit <= -.3f || Tile.IsBlank(image, x, y, w, h)) continue;
                    var candidate = Consider(image, x, y, s.Column, s.Row, w, h, fit);
                    // Without clear sides, only a good match makes it a tile.
                    if (fit > .1f || candidate.Score >= Sure) found.Add(candidate);
                }
            return found;
        }).ToList();

        // Take the best explanation of each part of the page first.
        var taken = new bool[cells, cells];
        var tiles = new List<Candidate>();
        foreach (var c in candidates.OrderByDescending(c => c.Rank))
        {
            var free = true;
            for (var r = c.Row; r < c.Row + c.H; r++) for (var k = c.Column; k < c.Column + c.W; k++) free &= !taken[r, k];
            if (!free) continue;
            for (var r = c.Row; r < c.Row + c.H; r++) for (var k = c.Column; k < c.Column + c.W; k++) taken[r, k] = true;
            tiles.Add(c);
        }
        return [.. tiles.OrderBy(t => t.Row).ThenBy(t => t.Column).Select(t => ToPageTile(image, grid, t))];
    }

    private const int MostCells = 8;
    private sealed record Candidate(int Column, int Row, int W, int H, float Fit, (string Id, float Score)[] Best, float Score, bool Certain)
    {
        public double Rank => Score + .5 * Fit + .015 * Math.Sqrt(W * H);
    }

    private Candidate Consider(Raster image, int x, int y, int column, int row, int w, int h, float fit)
    {
        var print = new Print(image, x + w * Tile.Cell, y);
        var best = _groups.FirstOrDefault(g => (g.W, g.H) == (w, h)) is { } group ? BestInGroup(group, Tile.Icon(image, x, y, w, h), print) : [];
        var score = best.Length > 0 ? best[0].Score : 0;
        var lead = score - (best.Length > 1 ? best[1].Score : 0);
        var certain = (score >= Clear && lead >= ClearLead) || (score >= LeadCounts && lead >= SureLead);
        // Attachments change a gun's shape and size, so go by its name alone.
        if ((score < Sure || _items[best[0].Id].IsGun) && w >= 2 && h <= 3 && BestGuns(print) is [{ Score: >= .6f } gun, .. var others])
            (best, score, certain) = ([gun, .. others], gun.Score, others.Length == 0 || gun.Score - others[0].Score >= .04f);
        return new Candidate(column, row, w, h, fit, best, score, certain);
    }

    private PageTile ToPageTile(Raster image, (int X, int Y) grid, Candidate t)
    {
        var (x, y) = (grid.X + t.Column * Tile.Cell, grid.Y + t.Row * Tile.Cell);
        var (right, bottom) = (x + t.W * Tile.Cell, y + t.H * Tile.Cell);
        int? count = 1;
        if (t.Best.Length > 0 && _items[t.Best[0].Id] is { StackSize: > 1 } stack)
            count = StackCount.Read(image, right, bottom) is { } n && n <= stack.StackSize ? n : null;
        return new PageTile(t.Column, t.Row, t.W, t.H, [.. t.Best.Select(b => b.Id)], t.Certain, Tile.HasTick(image, right, bottom), count, t.Score,
            t.Certain && count is not null ? null : image.ToPng(x, y, right - x + 1, bottom - y + 1));
    }

    private (string Id, float Score)[] BestGuns(Print print)
    {
        var rough = _guns.Select((g, i) => (Index: i, Score: print.Match(g.Label))).OrderByDescending(g => g.Score).Take(Finalists).ToList();
        return rough.Count == 0 || rough[0].Score < Minimum ? [] : [.. rough.Select(g => (_guns[g.Index].Id, Score: print.MatchFinely(_guns[g.Index].Label)))
            .OrderByDescending(g => g.Score).Take(Listed)];
    }

    /// <summary>
    /// The name printed on a tile. It can sit a pixel or two away from where the reference image has it, so this tries
    /// several positions: a few for every item, then many for the finalists, whose names may differ by one character.
    /// </summary>
    private sealed class Print(Raster image, int right, int top)
    {
        private readonly float[][] _rough =
            [.. from dx in Enumerable.Range(-2, 5) from dy in Enumerable.Range(-2, 4) select Tile.Label(image, right + dx, top + dy, Tile.GamePrint)];
        private readonly Lazy<float[][]> _fine = new(() =>
            [.. from dx in Enumerable.Range(-5, 11) from dy in Enumerable.Range(-5, 8) select Tile.Label(image, right + dx / 2f, top + dy / 2f, Tile.GamePrint)]);

        public float MatchRoughly(ReadOnlySpan<float> reference) => Math.Max(TensorPrimitives.Dot(_rough[5], reference), TensorPrimitives.Dot(_rough[14], reference));
        public float Match(ReadOnlySpan<float> reference) => Best(_rough, reference);
        public float MatchFinely(ReadOnlySpan<float> reference) => Best(_fine.Value, reference);

        private static float Best(float[][] positions, ReadOnlySpan<float> reference)
        {
            var best = -1f;
            foreach (var p in positions) best = Math.Max(best, TensorPrimitives.Dot(p, reference));
            return best;
        }
    }

    /// <summary>Recognises the item at a point. Fast enough to feel immediate.</summary>
    public Located Locate(Raster screen, double cursorX, double cursorY)
    {
        var (image, scale) = ToStandardSize(screen);
        var (cx, cy) = ((int)(cursorX * scale), (int)(cursorY * scale));

        // Several grids can be on screen, each aligned differently. Use whichever alignment explains the pointed-at item best.
        var grids = new[] { 2, 3, 5 }.Select(cells => FindGrid(image, cx, cy, cells * Tile.Cell)).Distinct().ToList();
        var found = grids.Select(g => (Grid: g, Match: Pick(MatchAround(image, g, cx, cy, 0)).FirstOrDefault(m => Covers(m, cx, cy))))
            .Where(x => x.Match.Group is not null).OrderByDescending(x => Rank(x.Match)).ToList();
        return found.Count > 0
            ? new Located(ToItem(image, found[0].Match), image, found[0].Grid, cx, cy)
            : new Located(null, image, grids[grids.Count / 2], cx, cy);
    }

    /// <summary>
    /// Recognises everything else in the same grid, which takes around a second. Beyond the grid's edge there is only
    /// scenery and interface, so this leaves out weak matches.
    /// </summary>
    public IReadOnlyList<FoundItem> Surroundings(Located at) =>
        [.. Pick(MatchAround(at.Image, at.Grid, at.X, at.Y, 10)).Select(m => ToItem(at.Image, m)).Where(i => i.Score >= SureInGrid)
            .OrderBy(i => i.Top).ThenBy(i => i.Left)];

    /// <summary>Finds where grid lines fall near a point: thin lines repeating every 63 pixels.</summary>
    private static (int X, int Y) FindGrid(Raster image, int cx, int cy, int reach)
    {
        var (left, right) = (Math.Max(cx - reach, 1), Math.Min(cx + reach, image.Width - 1));
        var (top, bottom) = (Math.Max(cy - reach, 1), Math.Min(cy + reach, image.Height - 1));
        var columns = new double[Tile.Cell];
        var rows = new double[Tile.Cell];
        for (var y = top; y < bottom; y++)
            for (var x = left; x < right; x++)
            {
                var twice = 2 * image.Luma(x, y);
                columns[x % Tile.Cell] += Math.Min(Math.Abs(twice - image.Luma(x - 1, y) - image.Luma(x + 1, y)), 40);
                rows[y % Tile.Cell] += Math.Min(Math.Abs(twice - image.Luma(x, y - 1) - image.Luma(x, y + 1)), 40);
            }
        return (Array.IndexOf(columns, columns.Max()), Array.IndexOf(rows, rows.Max()));
    }

    /// <summary>Scores every tile position that covers the cursor's cell or lies within some cells of it.</summary>
    private List<Match> MatchAround(Raster image, (int X, int Y) grid, int cx, int cy, int cells)
    {
        var (column, row) = ((cx - grid.X + Tile.Cell) / Tile.Cell - 1, (cy - grid.Y + Tile.Cell) / Tile.Cell - 1);
        var biggest = _groups.Count == 0 ? 0 : _groups.Max(g => Math.Max(g.W, g.H)) - 1;
        var spots = from r in Enumerable.Range(row - cells - biggest, 2 * cells + biggest + 1)
                    from c in Enumerable.Range(column - cells - biggest, 2 * cells + biggest + 1)
                    let x = grid.X + c * Tile.Cell
                    let y = grid.Y + r * Tile.Cell
                    where x >= 0 && y >= 0
                    select (X: x, Y: y, C: c, R: r);
        // Labels depend only on a tile's top right corner, so tiles of different widths share them.
        var labels = new System.Collections.Concurrent.ConcurrentDictionary<(int, int), Lazy<Print>>();
        return spots.AsParallel().SelectMany(s =>
        {
            var found = new List<Match>();
            foreach (var g in _groups)
            {
                if (s.C + g.W <= column - cells || s.R + g.H <= row - cells) continue;
                var right = s.X + Tile.Cell * g.W;
                if (right >= image.Width || s.Y + Tile.Cell * g.H >= image.Height || Tile.IsBlank(image, s.X, s.Y, g.W, g.H)) continue;
                var label = labels.GetOrAdd((right, s.Y), _ => new Lazy<Print>(() => new Print(image, right, s.Y))).Value;
                if (BestInGroup(g, Tile.Icon(image, s.X, s.Y, g.W, g.H), label) is { Length: > 0 } best && best[0].Score >= Minimum)
                    found.Add(new Match(best[0].Score, s.X, s.Y, g, best));
            }
            return found;
        }).ToList();
    }

    private static (string Id, float Score)[] BestInGroup(Group g, float[] icon, Print print)
    {
        Span<(int Index, float Art, float Score)> best = new (int, float, float)[Finalists];
        for (var i = 0; i < g.Ids.Length; i++)
        {
            var art = TensorPrimitives.Dot(icon, g.Icons.AsSpan(i * g.IconLength, g.IconLength));
            // Trying every label position is slow, so only do it when it could still put the item on the list.
            var target = Math.Max(best[^1].Score, Minimum - .1f);
            if (Combine(art, 1) <= target) continue;
            var reference = g.Labels.AsSpan(i * Tile.LabelLength, Tile.LabelLength);
            if (Combine(art, print.MatchRoughly(reference) + LabelNudgeGain) <= target) continue;
            var score = Combine(art, print.Match(reference));
            if (score <= target) continue;
            var at = best.Length - 1;
            for (; at > 0 && best[at - 1].Score < score; at--) best[at] = best[at - 1];
            best[at] = (i, art, score);
        }
        // Look-alikes, such as keys and ammunition, often differ only in their name, so let the name decide between finalists.
        var finalists = new List<(string Id, float Score, float Order)>();
        foreach (var (i, art, score) in best)
            if (score > 0 && print.MatchFinely(g.Labels.AsSpan(i * Tile.LabelLength, Tile.LabelLength)) is var name)
                finalists.Add((g.Ids[i], Combine(art, name), Combine(art, name) + .15f * name));
        return [.. finalists.OrderByDescending(f => f.Order).DistinctBy(f => f.Id).Take(Listed).Select(f => (f.Id, f.Score))];
    }

    /// <summary>
    /// Some reference art is lit or framed differently from the game's, so poor art doesn't veto a good label,
    /// and near-perfect art can stand on its own when the label is hard to read.
    /// </summary>
    private static float Combine(float art, float label) =>
        Math.Max(LabelShare * label + (1 - LabelShare) * Math.Max(art, IconFloor), IconAlone * art + .6f * Math.Max(art - .85f, 0));

    // Prefer bigger tiles slightly: part of a large item can resemble a small one.
    private static double Rank(Match m) => m.Score + .015 * Math.Sqrt(m.Group.W * m.Group.H);
    private static bool Covers(Match m, int x, int y) =>
        x >= m.X && y >= m.Y && x < m.X + m.Group.W * Tile.Cell && y < m.Y + m.Group.H * Tile.Cell;

    /// <summary>Keeps the best matches that don't overlap.</summary>
    private static List<Match> Pick(List<Match> matches)
    {
        var kept = new List<Match>();
        foreach (var m in matches.OrderByDescending(Rank))
            if (!kept.Any(k => m.X < k.X + k.Group.W * Tile.Cell && k.X < m.X + m.Group.W * Tile.Cell
                && m.Y < k.Y + k.Group.H * Tile.Cell && k.Y < m.Y + m.Group.H * Tile.Cell)) kept.Add(m);
        return kept;
    }

    private static FoundItem ToItem(Raster image, Match m) => new(m.Best[0].Id, m.X, m.Y, m.Group.W, m.Group.H, m.Score,
        m.Score >= Sure || (m.Score >= LeadCounts && m.Score - (m.Best.Length > 1 ? m.Best[1].Score : 0) >= SureLead), m.Score >= Clear,
        [.. m.Best.Skip(1).Select(b => b.Id)], Tile.HasTick(image, m.X + Tile.Cell * m.Group.W, m.Y + Tile.Cell * m.Group.H));
}
