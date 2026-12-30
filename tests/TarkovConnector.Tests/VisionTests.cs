using SkiaSharp;
using TarkovConnector.Core;
using TarkovConnector.Vision;

namespace TarkovConnector.Tests;

/// <summary>Draws made-up items on a made-up screen, so no game artwork is needed.</summary>
public sealed class VisionTests(VisionTests.Fixture fixture) : IClassFixture<VisionTests.Fixture>
{
    private const int Cell = 63, GridX = 700, GridY = 200;
    private static readonly (string Id, int W, int H)[] Kinds =
        [("Alpha", 1, 1), ("Bravo", 1, 1), ("Charlie", 1, 1), ("Delta", 2, 1), ("Echo", 2, 2), ("Foxtrot", 1, 2)];

    // Not a static field: it loads pictures on other threads, which would wait forever for this class to initialise.
    public sealed class Fixture
    {
        public ItemRecognizer Recognizer { get; } = new(
            Kinds.Select(k => new Item(k.Id, k.Id, k.Id, "", k.W, k.H, 1, new HashSet<string>(), 0, null, null, [])).ToList(), id => Png(Reference(id)));
    }
    private ItemRecognizer Recognizer => fixture.Recognizer;

    private static SKBitmap Reference(string id)
    {
        var (_, w, h) = Kinds.Single(k => k.Id == id);
        var bitmap = new SKBitmap(Cell * w + 1, Cell * h + 1);
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(new SKColor(30, 38, 42));
        var random = new Random(id[0]);
        using var paint = new SKPaint();
        for (var i = 0; i < 6 * w * h; i++)
        {
            paint.Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256));
            canvas.DrawRect(random.Next(4, bitmap.Width - 24), random.Next(16, bitmap.Height - 24), random.Next(8, 20), random.Next(8, 20), paint);
        }
        // Stands in for the printed name: a pattern unique to the item.
        paint.Color = SKColors.White;
        for (var x = 0; x < 30; x += 2) if (random.Next(2) == 0) canvas.DrawRect(bitmap.Width - 34 + x, 3, 2, random.Next(4, 9), paint);
        paint.Style = SKPaintStyle.Stroke;
        paint.Color = new SKColor(90, 100, 104);
        canvas.DrawRect(.5f, .5f, bitmap.Width - 1, bitmap.Height - 1, paint);
        return bitmap;
    }

    private static byte[] Png(SKBitmap bitmap) { using (bitmap) return bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray(); }

    private static Raster Screen(double scale, params (string Id, int Column, int Row)[] items)
    {
        using var screen = new SKBitmap(1920, 1080);
        using (var canvas = new SKCanvas(screen))
        {
            canvas.Clear(new SKColor(12, 12, 13));
            foreach (var (id, column, row) in items)
            {
                using var item = Reference(id);
                canvas.DrawBitmap(item, GridX + column * Cell, GridY + row * Cell, SKSamplingOptions.Default);
            }
        }
        using var sized = screen.Resize(new SKSizeI((int)(1920 * scale), (int)(1080 * scale)), new SKSamplingOptions(SKCubicResampler.Mitchell));
        return Raster.Decode(sized.Encode(SKEncodedImageFormat.Png, 100).ToArray())!;
    }

    private static (double, double) Middle(double scale, int column, int row) =>
        ((GridX + (column + .5) * Cell) * scale, (GridY + (row + .5) * Cell) * scale);

    [Theory]
    [InlineData(1)]
    [InlineData(4 / 3.0)] // 2560x1440
    [InlineData(2)]
    public void Names_the_item_under_the_pointer_at_any_resolution(double scale)
    {
        var screen = Screen(scale, ("Alpha", 0, 0), ("Bravo", 1, 0), ("Delta", 2, 0), ("Echo", 0, 1), ("Foxtrot", 2, 1));
        foreach (var (id, column, row) in new[] { ("Alpha", 0, 0), ("Bravo", 1, 0), ("Delta", 3, 0), ("Echo", 1, 2), ("Foxtrot", 2, 2) })
        {
            var (x, y) = Middle(scale, column, row);
            var found = Recognizer.Locate(screen, x, y).Item;
            Assert.Equal(id, found?.ItemId);
            Assert.True(found!.Confident);
            Assert.False(found.FoundInRaid);
        }
    }

    [Fact]
    public void A_tooltip_over_the_item_calls_for_another_look()
    {
        var screen = Screen(1, ("Alpha", 0, 0), ("Bravo", 1, 0), ("Charlie", 0, 1));
        var (x, y) = Middle(1, 0, 0);
        Assert.True(Recognizer.Locate(screen, x, y).Item!.Clear);
        for (var ty = (int)y - 34; ty < y - 6; ty++)
            for (var tx = (int)x - 90; tx < x + 90; tx++) screen.Rgb.AsSpan((ty * screen.Width + tx) * 3, 3).Fill(8);
        Assert.False(Recognizer.Locate(screen, x, y).Item is { Clear: true });
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(150, 21)] // The window has been dragged.
    public void Reads_a_page_of_the_search_window(int dx, int dy)
    {
        using var screen = new SKBitmap(1920, 1080);
        using (var canvas = new SKCanvas(screen))
        {
            canvas.Clear(new SKColor(12, 12, 13));
            using var title = SKBitmap.Decode(typeof(ItemRecognizer).Assembly.GetManifestResourceStream("search-title.png"));
            canvas.DrawBitmap(title, 565 + dx, 68 + dy, SKSamplingOptions.Default);
            foreach (var (id, column, row) in new[] { ("Alpha", 0, 0), ("Echo", 1, 0), ("Delta", 3, 0), ("Charlie", 3, 1), ("Foxtrot", 0, 1) })
            {
                using var item = Reference(id);
                canvas.DrawBitmap(item, 574 + dx + column * Cell, 127 + dy + row * Cell, SKSamplingOptions.Default);
            }
        }
        var image = Raster.Decode(screen.Encode(SKEncodedImageFormat.Png, 100).ToArray())!;
        var page = Recognizer.ReadSearchPage(image, 940 + dx, 900 + dy);
        Assert.Equal(["Alpha", "Echo", "Delta", "Foxtrot", "Charlie"], page!.Select(t => t.Best[0]));
        Assert.All(page!, t => Assert.Equal(1, t.Count));
        Assert.Null(Recognizer.ReadSearchPage(image, 700 + dx, 300 + dy)); // Pointing at an item instead.
    }

    [Fact]
    public void Lists_everything_in_the_grid_including_repeats()
    {
        var (x, y) = Middle(1, 0, 0);
        var at = Recognizer.Locate(Screen(1, ("Alpha", 0, 0), ("Charlie", 1, 0), ("Charlie", 2, 0), ("Echo", 0, 1)), x, y);
        Assert.Equal(["Alpha", "Charlie", "Charlie", "Echo"], Recognizer.Surroundings(at).Select(i => i.ItemId));
    }

    [Fact]
    public void Finds_nothing_on_an_empty_cell_or_at_the_screen_edge()
    {
        var screen = Screen(1, ("Alpha", 0, 0));
        var (x, y) = Middle(1, 4, 4);
        Assert.Null(Recognizer.Locate(screen, x, y).Item);
        foreach (var (ex, ey) in new[] { (0, 0), (1919, 1079), (1919, 0), (0, 1079) }) Assert.Null(Recognizer.Locate(screen, ex, ey).Item);
    }

    [Fact]
    public void Unreadable_or_wrongly_sized_pictures_are_left_out()
    {
        Item Named(string id) => new(id, id, id, "", 1, 1, 1, new HashSet<string>(), 0, null, null, []);
        var recognizer = new ItemRecognizer([Named("a"), Named("b"), Named("c"), Named("d")],
            id => id switch { "a" => null, "b" => [1, 2, 3], "c" => Png(Reference("Echo")), _ => Png(Reference("Alpha")) });
        Assert.Equal(1, recognizer.ItemCount);
    }
}
