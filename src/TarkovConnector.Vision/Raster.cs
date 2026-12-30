using SkiaSharp;

namespace TarkovConnector.Vision;

/// <summary>An RGB image with 0-255 float channels, stored row by row.</summary>
public sealed class Raster(int width, int height, float[] rgb)
{
    public int Width => width;
    public int Height => height;
    public float[] Rgb => rgb;

    public Raster(int width, int height) : this(width, height, new float[width * height * 3]) { }

    public static Raster? Decode(byte[] encoded)
    {
        var info = SKBitmap.DecodeBounds(encoded);
        if (info.Width == 0) return null;
        using var bitmap = SKBitmap.Decode(encoded, info.WithColorType(SKColorType.Bgra8888).WithAlphaType(SKAlphaType.Unpremul));
        return bitmap is null ? null : FromBgra(bitmap.GetPixelSpan(), bitmap.Width, bitmap.Height, bitmap.RowBytes);
    }

    /// <summary>Encodes part of the image as a PNG.</summary>
    public byte[] ToPng(int left, int top, int partWidth, int partHeight)
    {
        using var bitmap = new SKBitmap(partWidth, partHeight, SKColorType.Bgra8888, SKAlphaType.Opaque);
        for (var y = 0; y < partHeight; y++)
            for (var x = 0; x < partWidth; x++)
            {
                var o = ((top + y) * width + left + x) * 3;
                bitmap.SetPixel(x, y, new SKColor(Channel(rgb[o]), Channel(rgb[o + 1]), Channel(rgb[o + 2])));
            }
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();

        static byte Channel(float v) => (byte)Math.Clamp(v + .5f, 0, 255);
    }

    public static Raster FromBgra(ReadOnlySpan<byte> pixels, int width, int height, int stride)
    {
        var result = new Raster(width, height);
        for (var y = 0; y < height; y++)
        {
            var row = pixels.Slice(y * stride, width * 4);
            for (int x = 0, o = y * width * 3; x < width; x++, o += 3)
                (result.Rgb[o], result.Rgb[o + 1], result.Rgb[o + 2]) = (row[x * 4 + 2], row[x * 4 + 1], row[x * 4]);
        }
        return result;
    }

    /// <summary>Resizes a region by averaging the source area under each output pixel.</summary>
    public Raster Resize(double left, double top, double sourceWidth, double sourceHeight, int toWidth, int toHeight)
    {
        var xs = Spans(left, sourceWidth, toWidth, width);
        var ys = Spans(top, sourceHeight, toHeight, height);
        var (firstRow, lastRow) = (ys[0].Start, ys[^1].Start + ys[^1].Weights.Length);
        var middle = new float[toWidth * (lastRow - firstRow) * 3];
        for (var y = firstRow; y < lastRow; y++)
            for (var x = 0; x < toWidth; x++)
            {
                float r = 0, g = 0, b = 0;
                var o = (y * width + xs[x].Start) * 3;
                foreach (var w in xs[x].Weights) { r += w * rgb[o]; g += w * rgb[o + 1]; b += w * rgb[o + 2]; o += 3; }
                var t = ((y - firstRow) * toWidth + x) * 3;
                (middle[t], middle[t + 1], middle[t + 2]) = (r, g, b);
            }
        var result = new Raster(toWidth, toHeight);
        for (var y = 0; y < toHeight; y++)
            for (var k = 0; k < ys[y].Weights.Length; k++)
            {
                var from = middle.AsSpan((ys[y].Start + k - firstRow) * toWidth * 3, toWidth * 3);
                var into = result.Rgb.AsSpan(y * toWidth * 3, toWidth * 3);
                for (var i = 0; i < into.Length; i++) into[i] += ys[y].Weights[k] * from[i];
            }
        return result;
    }

    private static (int Start, float[] Weights)[] Spans(double offset, double length, int to, int limit)
    {
        var spans = new (int, float[])[to];
        var step = length / to;
        for (var i = 0; i < to; i++)
        {
            var (from, until) = (offset + i * step, offset + (i + 1) * step);
            var start = Math.Clamp((int)Math.Floor(from), 0, limit - 1);
            var end = Math.Clamp((int)Math.Ceiling(until), start + 1, limit);
            var weights = new float[end - start];
            for (var k = 0; k < weights.Length; k++)
                weights[k] = (float)Math.Max(Math.Min(until, start + k + 1) - Math.Max(from, start + k), 0);
            var sum = weights.Sum();
            if (sum <= 0) (weights[0], sum) = (1, 1);
            for (var k = 0; k < weights.Length; k++) weights[k] /= sum;
            spans[i] = (start, weights);
        }
        return spans;
    }

    /// <summary>A quarter turn clockwise, which is how the game draws rotated items.</summary>
    public Raster RotateClockwise()
    {
        var result = new Raster(height, width);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                rgb.AsSpan((y * width + x) * 3, 3).CopyTo(result.Rgb.AsSpan((x * height + height - 1 - y) * 3, 3));
        return result;
    }

    /// <summary>Brightness between pixels.</summary>
    public float Luma(float x, float y)
    {
        var (left, top) = ((int)MathF.Floor(x), (int)MathF.Floor(y));
        var (fx, fy) = (x - left, y - top);
        return (Luma(left, top) * (1 - fx) + Luma(left + 1, top) * fx) * (1 - fy)
            + (Luma(left, top + 1) * (1 - fx) + Luma(left + 1, top + 1) * fx) * fy;
    }

    public float Luma(int x, int y)
    {
        var o = (Math.Clamp(y, 0, height - 1) * width + Math.Clamp(x, 0, width - 1)) * 3;
        return .299f * rgb[o] + .587f * rgb[o + 1] + .114f * rgb[o + 2];
    }
}
