using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.Logging.Abstractions;
using SkiaSharp;
using TarkovConnector.App;
using TarkovConnector.Core;
using static TarkovConnector.Tests.TestData;

namespace TarkovConnector.Tests;

public sealed partial class OverlayTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(_dir, true);
    private Overlay NewOverlay(LiveFeed feed) => new(feed, null!, _dir, NullLogger<Overlay>.Instance);

    [Fact]
    public void Card_gives_the_verdict_the_reason_and_the_price()
    {
        var c = Catalog([Item("bolt", 1500, w: 2), Item("gpu", 90_000)], [Task("Farming", [Give("o", 2, true, "bolt")])]);
        var advisor = new Advisor(c, new PlayerState(), Now);
        var keep = OverlayCard.For(advisor.ForItem(c.Items["bolt"], true), true, false);
        Assert.Equal(("KEEP", "bolt", "Needed now: Farming (2 to go)", "₽1,500 · ₽750 per slot · Therapist"), (keep.Headline, keep.Name, keep.Detail, keep.Worth));
        var unsure = OverlayCard.For(advisor.ForItem(c.Items["gpu"], false), false, true);
        Assert.Equal(("NOT SURE", "gpu?", "If it is: sell. Sell to Therapist (not found in raid)"), (unsure.Headline, unsure.Name, unsure.Detail));
    }

    [Theory]
    [InlineData(Corner.TopLeft, 1800, 900, 32, 32)]
    [InlineData(Corner.BottomRight, 100, 100, 2560 - 32 - 500, 1440 - 32 - 200)]
    [InlineData(Corner.TopLeft, 200, 150, 2560 - 32 - 500, 32)] // The pointer is under the card.
    [InlineData(Corner.TopLeft, 700, 300, 2560 - 32 - 500, 32)] // A long item could reach under it.
    public void Card_goes_in_its_corner_unless_the_item_is_there(Corner corner, int px, int py, int x, int y)
    {
        Assert.Equal((x, y), OverlayCard.Place(corner, 500, 200, (0, 0, 2560, 1440), px, py));
        Assert.Equal((x - 2560, y), OverlayCard.Place(corner, 500, 200, (-2560, 0, 2560, 1440), px - 2560, py)); // Second monitor on the left.
    }

    [Fact]
    public void Long_text_makes_the_card_taller_but_not_endless()
    {
        using var small = OverlayCard.Notice("Page 1 added", "Short").Draw(1);
        using var large = OverlayCard.Notice("Page 1 added", "Short").Draw(4 / 3f);
        using var endless = OverlayCard.Notice("Title", string.Join(' ', Enumerable.Repeat("word", 5000))).Draw(1);
        Assert.Equal((380, 507), (small.Width, large.Width));
        Assert.True(endless.Height < 200);
        Assert.Equal(0, small.GetPixel(0, 0).Alpha); // Rounded corner.
        Assert.Equal(255, small.GetPixel(190, 6).Alpha);
    }

    [Fact]
    public async Task Turning_it_off_is_remembered()
    {
        var overlay = NewOverlay(new LiveFeed());
        Assert.True(overlay.Status.Enabled);
        Assert.NotNull(await overlay.SetAsync(new(true, Corner.TopLeft, 500)));
        Assert.Null(await overlay.SetAsync(new(false, Corner.BottomRight, 4)));
        Assert.Equal(new OverlayStatus(false, Corner.BottomRight, 4, null), NewOverlay(new LiveFeed()).Status);
    }

    [Fact]
    public void Only_scans_reach_it()
    {
        var feed = new LiveFeed();
        var seen = new List<string?>();
        feed.Scanned += s => seen.Add(s.Message ?? s.Entries[0].ItemId);
        feed.Show(new(GameMode.Pve, "looked up on a phone", true));
        feed.Show(new(GameMode.Pve, "scanned", true), scanned: true);
        feed.ShowAround(new(GameMode.Pve, [("near", true)]));
        feed.Say("notice");
        Assert.Equal(["scanned", "notice"], seen);
    }

    [Fact]
    public void Window_lets_clicks_through_and_goes_away()
    {
        if (OperatingSystem.IsWindows()) CheckWindow();
    }

    [SupportedOSPlatform("windows")]
    private static void CheckWindow()
    {
#pragma warning disable CA1416 // The analyzer loses track of the platform inside lambdas.
        Exception? problem = null;
        using var window = new OverlayWindow(e => problem = e);
        static bool Within(int ms, Func<bool> done) => SpinWait.SpinUntil(done, ms);
        SKBitmap Picture() => OverlayCard.Notice("Test", "Test").Draw(1);
        var focus = GetForegroundWindow();

        window.Show(Picture(), 40, 40, TimeSpan.FromSeconds(30));
        Assert.True(Within(3000, () => window.Handle != 0 && IsWindowVisible(window.Handle)), problem?.ToString());
        Assert.Equal(0x080800A8, GetWindowLong(window.Handle, -20) & 0x080800A8); // Topmost, click-through, no taskbar button, layered, never focused.
        Assert.NotEqual(window.Handle, WindowFromPoint(new Point { X = 60, Y = 60 }));
        Assert.Equal(focus, GetForegroundWindow());

        window.Hide();
        Assert.Equal(0, window.Handle);

        window.Show(Picture(), 40, 40, TimeSpan.FromMilliseconds(100));
        Assert.True(Within(3000, () => window.Handle != 0), problem?.ToString());
        Assert.True(Within(5000, () => window.Handle == 0));
        Assert.Null(problem);
#pragma warning restore CA1416
    }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
}
