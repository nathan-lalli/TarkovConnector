using System.Numerics.Tensors;

namespace TarkovConnector.Vision;

/// <summary>
/// The game's item search window. Each page is a fixed grid that never cuts an item off, and items inside cases are
/// included, so its pages together show the whole stash. Coordinates are at 1080p scale.
/// </summary>
internal static class SearchWindow
{
    public const int Cells = 12;
    private const int TitleX = 565, TitleY = 68, GridX = 574, GridY = 127;
    private const float SameTitle = .8f;

    private static readonly (int Width, int Height, float[] Pixels) Title = LoadTitle();

    private static (int, int, float[]) LoadTitle()
    {
        using var stream = typeof(SearchWindow).Assembly.GetManifestResourceStream("search-title.png")!;
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        var image = Raster.Decode(bytes)!;
        return (image.Width, image.Height, Patch(image, 0, 0, image.Width, image.Height));
    }

    /// <summary>Finds the window by its title, given a pointer resting on the bar with the page arrows.</summary>
    /// <returns>The top left corner of the window's grid, or null if the pointer isn't on that bar.</returns>
    public static (int X, int Y)? FindGrid(Raster image, int pointerX, int pointerY)
    {
        const int size = Cells * Tile.Cell, bar = 38;
        // The window usually opens in the same place, but it can be dragged. The pointer narrows down where its title can be.
        var (score, x, y) = BestNear(image, TitleX, TitleY, 3);
        if (score < SameTitle || !OnBar(x, y))
        {
            var (fromX, fromY) = (pointerX - size - (GridX - TitleX), pointerY - size - bar - (GridY - TitleY));
            var rough = Enumerable.Range(0, bar / 2 + 1).AsParallel().Select(row =>
            {
                var best = (Score: 0f, X: 0, Y: 0);
                for (var column = Math.Max(fromX, 0); column <= pointerX; column += 2)
                    if (Score(image, column, fromY + row * 2) is var here && here > best.Score) best = (here, column, fromY + row * 2);
                return best;
            }).MaxBy(b => b.Score);
            (score, x, y) = BestNear(image, rough.X, rough.Y, 2);
            if (score < SameTitle || !OnBar(x, y)) return null;
        }
        var grid = (X: x + GridX - TitleX, Y: y + GridY - TitleY);
        return grid.X >= 0 && grid.X + size < image.Width && grid.Y + size < image.Height ? grid : null;

        bool OnBar(int titleX, int titleY) => pointerX - titleX - (GridX - TitleX) is >= 0 and <= size
            && pointerY - titleY - (GridY - TitleY) - size is > 0 and <= bar;
    }

    private static (float Score, int X, int Y) BestNear(Raster image, int x, int y, int reach)
    {
        var best = (Score: -1f, X: x, Y: y);
        for (var dy = -reach; dy <= reach; dy++)
            for (var dx = -reach; dx <= reach; dx++)
                if (Score(image, x + dx, y + dy) is var score && score > best.Score) best = (score, x + dx, y + dy);
        return best;
    }

    private static float Score(Raster image, int x, int y) =>
        TensorPrimitives.Dot(Patch(image, x, y, Title.Width, Title.Height), Title.Pixels);

    private static float[] Patch(Raster image, int left, int top, int width, int height)
    {
        var patch = new float[width * height];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++) patch[y * width + x] = image.Luma(left + x, top + y);
        var mean = patch.Average();
        for (var i = 0; i < patch.Length; i++) patch[i] -= mean;
        var norm = MathF.Sqrt(TensorPrimitives.SumOfSquares(patch)) + 100;
        for (var i = 0; i < patch.Length; i++) patch[i] /= norm;
        return patch;
    }

    /// <summary>How visible the line is on each side of every cell, from 0 to 1.</summary>
    public sealed class Borders
    {
        private readonly float[,] _left = new float[Cells + 1, Cells], _top = new float[Cells, Cells + 1];

        public Borders(Raster image, (int X, int Y) grid)
        {
            for (var i = 0; i <= Cells; i++)
                for (var k = 0; k < Cells; k++)
                {
                    var edge = i is 0 or Cells;
                    _left[i, k] = edge ? 1 : Strength(image, grid, i, k, true);
                    _top[k, i] = edge ? 1 : Strength(image, grid, k, i, false);
                }
        }

        /// <summary>
        /// How much a block of cells looks like one tile: 1 when every side has a line and none crosses it, -1 for the reverse.
        /// Single lines are unreliable, since faint ones get lost and artwork can imitate them, so whole sides are averaged.
        /// </summary>
        public float Fit(int column, int row, int w, int h)
        {
            var weakest = Math.Min(Math.Min(Down(column), Down(column + w)), Math.Min(Across(row), Across(row + h)));
            var crossing = 0f;
            for (var c = column + 1; c < column + w; c++) crossing = Math.Max(crossing, Down(c));
            for (var r = row + 1; r < row + h; r++) crossing = Math.Max(crossing, Across(r));
            return weakest - crossing;

            float Down(int c) { var sum = 0f; for (var r = row; r < row + h; r++) sum += _left[c, r]; return sum / h; }
            float Across(int r) { var sum = 0f; for (var c = column; c < column + w; c++) sum += _top[c, r]; return sum / w; }
        }
    }

    private static float Strength(Raster image, (int X, int Y) grid, int column, int row, bool leftSide)
    {
        const int from = 4, to = 60;
        Span<float> line = stackalloc float[to - from], beside = stackalloc float[to - from];
        var (x, y) = (grid.X + column * Tile.Cell, grid.Y + row * Tile.Cell);
        for (var i = from; i < to; i++)
        {
            float At(int across) => leftSide ? image.Luma(x + across, y + i) : image.Luma(x + i, y + across);
            line[i - from] = Math.Max(At(0), Math.Max(At(-1), At(1)));
            beside[i - from] = (At(-3) + At(3)) / 2;
        }
        // The low end of both ignores artwork and text that touch the line.
        line.Sort();
        beside.Sort();
        return Math.Clamp((line[line.Length / 5] - beside[beside.Length / 5] - 4) / 18, 0, 1);
    }
}
