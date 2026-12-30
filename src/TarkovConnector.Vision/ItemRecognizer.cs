using System.Numerics.Tensors;
using TarkovConnector.Core;

namespace TarkovConnector.Vision;

/// <param name="Confident">False when the match is poor, or weak with another item nearly as good.</param>
/// <param name="Clear">False when something such as a tooltip may be covering the item, so another look could do better.</param>
/// <param name="Alternatives">Next best items, best first.</param>
public sealed record FoundItem(
    string ItemId, int Left, int Top, int Width, int Height, float Score, bool Confident, bool Clear, IReadOnlyList<string> Alternatives, bool FoundInRaid);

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
    /// <summary>The middle of the label positions tried, and the most that moving off it is taken to improve a match.</summary>
    private const int LabelCentre = 4;
    private const float LabelNudgeGain = .4f;
    private const float Minimum = .45f, Sure = .6f, SureLead = .08f, SureInGrid = .58f, Clear = .65f, LeadCounts = .57f;

    private sealed record Group(int W, int H, string[] Ids, float[] Icons, float[] Labels)
    {
        public int IconLength => Tile.IconCell * W * Tile.IconCell * H * 3;
    }
    private readonly record struct Match(float Score, int X, int Y, Group Group, (string Id, float Score)[] Best);

    private readonly List<Group> _groups;
    public int ItemCount { get; }

    /// <param name="images">Encoded reference image by item ID. Items without one can't be recognised.</param>
    public ItemRecognizer(IEnumerable<Item> items, Func<string, byte[]?> images)
    {
        var references = items.Where(i => !i.IsPreset).AsParallel().AsOrdered().SelectMany(i => References(i, images(i.Id))).ToList();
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
        yield return (w, h, item.Id, Tile.Icon(image, 0, 0, w, h), label);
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

    /// <summary>Recognises the item at a point. Fast enough to feel immediate.</summary>
    public Located Locate(Raster screen, double cursorX, double cursorY)
    {
        // The interface scales with height, and is centred on screens wider than 16:9.
        var scale = 1080.0 / screen.Height;
        var image = screen.Height == 1080 ? screen
            : screen.Resize(0, 0, screen.Width, screen.Height, (int)Math.Round(screen.Width * scale), 1080);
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
        var labels = new System.Collections.Concurrent.ConcurrentDictionary<(int, int), Lazy<float[][]>>();
        return spots.AsParallel().SelectMany(s =>
        {
            var found = new List<Match>();
            foreach (var g in _groups)
            {
                if (s.C + g.W <= column - cells || s.R + g.H <= row - cells) continue;
                var right = s.X + Tile.Cell * g.W;
                if (right >= image.Width || s.Y + Tile.Cell * g.H >= image.Height || Tile.IsBlank(image, s.X, s.Y, g.W, g.H)) continue;
                // The game's label can sit a pixel or two away from the reference image's.
                var label = labels.GetOrAdd((right, s.Y), _ => new Lazy<float[][]>(() =>
                    [.. from dx in Enumerable.Range(0, 3) from dy in Enumerable.Range(-1, 3) select Tile.Label(image, right + dx, s.Y + dy)])).Value;
                if (BestInGroup(g, Tile.Icon(image, s.X, s.Y, g.W, g.H), label) is { Length: > 0 } best && best[0].Score >= Minimum)
                    found.Add(new Match(best[0].Score, s.X, s.Y, g, best));
            }
            return found;
        }).ToList();
    }

    private static (string Id, float Score)[] BestInGroup(Group g, float[] icon, float[][] labels)
    {
        Span<(string Id, float Score)> best = new (string, float)[4];
        for (var i = 0; i < g.Ids.Length; i++)
        {
            var art = TensorPrimitives.Dot(icon, g.Icons.AsSpan(i * g.IconLength, g.IconLength));
            // Trying every label position is slow, so only do it when it could still put the item on the list.
            var target = Math.Max(best[^1].Score, Minimum - .06f);
            if (Combine(art, 1) <= target) continue;
            var reference = g.Labels.AsSpan(i * Tile.LabelLength, Tile.LabelLength);
            var text = TensorPrimitives.Dot(labels[LabelCentre], reference);
            if (Combine(art, text + LabelNudgeGain) <= target) continue;
            foreach (var label in labels) text = Math.Max(text, TensorPrimitives.Dot(label, reference));
            var score = Combine(art, text);
            var known = -1;
            for (var k = 0; k < best.Length; k++) if (best[k].Id == g.Ids[i]) known = k;
            var at = known >= 0 ? known : best.Length - 1;
            if (score <= best[at].Score) continue;
            for (; at > 0 && best[at - 1].Score < score; at--) best[at] = best[at - 1];
            best[at] = (g.Ids[i], score);
        }
        return best.ToArray().Where(b => b.Id is not null).ToArray();
    }

    /// <summary>
    /// Some reference art is lit or framed differently from the game's, so poor art doesn't veto a good label,
    /// and near-perfect art can stand on its own when the label is hard to read.
    /// </summary>
    private static float Combine(float art, float label) =>
        Math.Max(LabelShare * label + (1 - LabelShare) * Math.Max(art, IconFloor), IconAlone * art);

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
