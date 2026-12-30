namespace TarkovConnector.Vision;

/// <summary>
/// Turns an item tile into numbers that can be compared. Works at 1080p scale, where an inventory cell is 63 pixels and
/// tarkov.dev's reference images match the game pixel for pixel. A tile w cells wide is 63w+1 pixels, border included.
/// </summary>
internal static class Tile
{
    public const int Cell = 63;
    public const int IconCell = 16;
    /// <summary>The game prints names slightly smaller than the reference images do.</summary>
    public const float GamePrint = .973f;
    public const int LabelWidth = 62, LabelHeight = 13, LabelLength = LabelWidth * LabelHeight;

    /// <summary>The artwork: small, blind to the name label, and paying little attention to counters and badges.</summary>
    public static float[] Icon(Raster image, int left, int top, int w, int h)
    {
        var small = image.Resize(left, top, Cell * w + 1, Cell * h + 1, IconCell * w, IconCell * h);
        var values = small.Rgb;
        Span<float> sum = stackalloc float[3];
        float total = 0;
        for (var y = 0; y < small.Height; y++)
            for (var x = 0; x < small.Width; x++)
            {
                var m = Weight(x, y, small.Width, small.Height);
                total += m;
                for (var c = 0; c < 3; c++)
                {
                    ref var v = ref values[(y * small.Width + x) * 3 + c];
                    v = MathF.Sqrt(Math.Max(v, 0) * 255); // Lift shadows: much of the game's gear is nearly black.
                    sum[c] += m * v;
                }
            }
        for (var i = 0; i < values.Length; i++)
            values[i] = (values[i] - sum[i % 3] / total) * Weight(i / 3 % small.Width, i / 3 / small.Width, small.Width, small.Height);
        return Normalise(values, 20);
    }

    private static float Weight(int x, int y, int width, int height)
    {
        if (y < 4 || y == height - 1 || x == 0 || x == width - 1) return 0;
        if (y >= height - 5) return .2f;
        return y >= height - 9 && x >= width - 5 ? .3f : 1;
    }

    /// <summary>The name printed in the top right corner, with the artwork behind it suppressed.</summary>
    /// <param name="right">The tile's right border.</param>
    /// <param name="scale">Size of the print relative to the reference images.</param>
    public static float[] Label(Raster image, float right, float top, float scale = 1)
    {
        const int blur = 4;
        var luma = new float[LabelLength];
        for (var y = 0; y < LabelHeight; y++)
            for (var x = 0; x < LabelWidth; x++)
                luma[y * LabelWidth + x] = image.Luma(right + (x - LabelWidth) * scale, top + (1 + y) * scale);
        var soft = Convolve(luma, [.2f, .6f, .2f]);
        var background = Convolve(luma, [.. Enumerable.Repeat(1f / (2 * blur + 1), 2 * blur + 1)]);
        var mean = 0f;
        for (var i = 0; i < soft.Length; i++) mean += soft[i] = Math.Max(soft[i] - background[i], 0);
        mean /= soft.Length;
        for (var i = 0; i < soft.Length; i++) soft[i] -= mean;
        return Normalise(soft, 8);
    }

    private const int TickWidth = 14, TickHeight = 13;
    /// <summary>The found in raid tick with its surroundings' average brightness taken away.</summary>
    private static readonly float[] Tick = Normalise(Centre([
        -1, -3, -3, -4, -5, -6, -8, -9, -8, -9, -7, -5, -9, -8,
        -2, -5, -5, -6, -7, -5, -5, -5, -7, -10, -8, -7, -10, -10,
        -3, -5, -7, -4, 5, 15, 18, 17, 12, 1, -6, 0, -1, -11,
        -5, -8, -6, 11, 24, 17, 7, 8, 16, 18, 13, 24, 16, -9,
        -7, -9, 6, 26, 9, -12, -19, -20, -13, 13, 36, 36, 7, -13,
        -8, -5, 19, 19, -3, -8, -20, -25, -12, 19, 34, 22, -10, -17,
        -10, -2, 23, 9, 8, 18, -2, -13, 10, 23, 26, 19, -13, -16,
        -10, -3, 24, 8, -2, 20, 23, 21, 21, 7, 12, 19, -13, -17,
        -9, -4, 21, 16, -10, -6, 18, 24, 3, -5, 21, 14, -13, -16,
        -7, -7, 9, 25, 8, -9, -5, -1, -2, 13, 24, 2, -12, -12,
        -7, -9, -7, 12, 26, 17, 8, 9, 19, 24, 8, -9, -14, -12,
        -13, -12, -16, -15, -2, 16, 20, 20, 13, -4, -17, -16, -19, -18,
        -13, -15, -17, -19, -19, -19, -18, -17, -17, -17, -17, -17, -18, -18,
    ]), 0);

    /// <summary>Looks for the found in raid tick in the bottom right corner, or just above the counter if there is one.</summary>
    /// <param name="right">The tile's right border.</param>
    /// <param name="bottom">The tile's bottom border.</param>
    public static bool HasTick(Raster image, int right, int bottom)
    {
        const int blur = 4;
        var best = 0f;
        var patch = new float[TickWidth * TickHeight];
        foreach (var up in (int[])[15, 28])
            for (var dy = -1; dy <= 1; dy++)
                for (var dx = -1; dx <= 1; dx++)
                {
                    for (var y = 0; y < TickHeight; y++)
                        for (var x = 0; x < TickWidth; x++)
                        {
                            var (px, py) = (right - 16 + dx + x, bottom - up + dy + y);
                            var around = 0f;
                            for (var ky = -blur; ky <= blur; ky++)
                                for (var kx = -blur; kx <= blur; kx++) around += image.Luma(px + kx, py + ky);
                            patch[y * TickWidth + x] = image.Luma(px, py) - around / ((2 * blur + 1) * (2 * blur + 1));
                        }
                    best = Math.Max(best, System.Numerics.Tensors.TensorPrimitives.Dot(Normalise(Centre(patch), 20), Tick));
                }
        return best > .6f; // In real screenshots, tiles without a tick reach 0.4 and tiles with one start at 0.79.
    }

    private static float[] Centre(float[] v)
    {
        var mean = v.Average();
        for (var i = 0; i < v.Length; i++) v[i] -= mean;
        return v;
    }

    private static float[] Convolve(float[] source, float[] kernel)
    {
        var reach = kernel.Length / 2;
        var middle = new float[LabelLength];
        var result = new float[LabelLength];
        for (var y = 0; y < LabelHeight; y++)
            for (var x = 0; x < LabelWidth; x++)
                for (var k = -reach; k <= reach; k++)
                    middle[y * LabelWidth + x] += kernel[k + reach] * source[y * LabelWidth + Math.Clamp(x + k, 0, LabelWidth - 1)];
        for (var y = 0; y < LabelHeight; y++)
            for (var x = 0; x < LabelWidth; x++)
                for (var k = -reach; k <= reach; k++)
                    result[y * LabelWidth + x] += kernel[k + reach] * middle[Math.Clamp(y + k, 0, LabelHeight - 1) * LabelWidth + x];
        return result;
    }

    /// <param name="floor">Keeps near-blank tiles from being amplified into confident nonsense.</param>
    private static float[] Normalise(float[] v, float floor)
    {
        var norm = MathF.Sqrt(System.Numerics.Tensors.TensorPrimitives.SumOfSquares(v)) + floor;
        for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }

    /// <summary>Whether a tile has anything drawn in it. Empty and unsearched cells are almost flat.</summary>
    public static bool IsBlank(Raster image, int left, int top, int w, int h)
    {
        double sum = 0, squares = 0;
        var n = 0;
        for (var y = top + 2; y < top + Cell * h - 1; y += 2)
            for (var x = left + 2; x < left + Cell * w - 1; x += 2, n++)
            {
                var l = image.Luma(x, y);
                (sum, squares) = (sum + l, squares + l * l);
            }
        return squares / n - sum / n * (sum / n) < 16;
    }
}
