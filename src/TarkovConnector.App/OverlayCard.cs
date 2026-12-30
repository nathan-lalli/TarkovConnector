using System.Text.Json.Serialization;
using SkiaSharp;
using TarkovConnector.Core;

namespace TarkovConnector.App;

[JsonConverter(typeof(JsonStringEnumConverter<Corner>))]
public enum Corner { TopLeft, TopRight, BottomLeft, BottomRight }

/// <summary>A short answer to show on top of the game.</summary>
/// <param name="Color">Colour of the headline and the edge.</param>
public sealed record OverlayCard(string Headline, SKColor Color, string? Name, string Detail, string? Worth)
{
    private const int Width = 380, Edge = 6, Padding = 16;
    private static readonly SKColor Text = new(0xE4, 0xE2, 0xDA), Dim = new(0xB4, 0xB2, 0xAA), Back = new(0x17, 0x18, 0x1A);

    public static OverlayCard For(ItemAdvice a, bool foundInRaid, bool unsure)
    {
        var (headline, color) = a.Verdict switch
        {
            Verdict.Keep => ("KEEP", new SKColor(0x5F, 0xBF, 0x6B)),
            Verdict.KeepForLater => ("KEEP FOR LATER", new SKColor(0x6F, 0xB0, 0xE0)),
            Verdict.Sell => ("SELL", new SKColor(0xE0, 0xB4, 0x4C)),
            _ => ("LEAVE", new SKColor(0xA3, 0xA3, 0xA3)),
        };
        var worth = a.Sell.Best is not { } best ? null : FormattableString.Invariant($"₽{best.NetRub:N0}")
            + (a.Item.Slots > 1 ? FormattableString.Invariant($" · ₽{a.Sell.PerSlot:N0} per slot") : "") + $" · {best.Where}";
        return new OverlayCard(unsure ? "NOT SURE" : headline, unsure ? Dim : color, a.Item.Name + (unsure ? "?" : ""),
            (unsure ? $"If it is: {headline.ToLowerInvariant()}. " : "") + a.Summary + (foundInRaid ? "" : " (not found in raid)"), worth);
    }

    public static OverlayCard Notice(string title, string message) => new(title, Text, null, message, null);

    /// <summary>Where to put a card on a monitor. It moves to the other side rather than cover what the player points at.</summary>
    public static (int X, int Y) Place(Corner corner, int width, int height, (int Left, int Top, int Width, int Height) monitor, int pointerX, int pointerY)
    {
        var gap = 24 * monitor.Height / 1080;
        var clear = 260 * monitor.Height / 1080; // Room for an item four cells long.
        var left = monitor.Left + gap;
        var right = monitor.Left + monitor.Width - gap - width;
        var y = corner is Corner.TopLeft or Corner.TopRight ? monitor.Top + gap : monitor.Top + monitor.Height - gap - height;
        var (x, other) = corner is Corner.TopLeft or Corner.BottomLeft ? (left, right) : (right, left);
        var covers = pointerX > x - clear && pointerX < x + width + clear && pointerY > y - clear && pointerY < y + height + clear;
        return (covers ? other : x, y);
    }

    /// <param name="scale">1 on a monitor 1080 pixels tall.</param>
    public SKBitmap Draw(float scale, SKTypeface? typeface = null)
    {
        using var regular = typeface is null ? SKTypeface.FromFamilyName("Segoe UI") : null;
        using var bold = typeface is null ? SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Bold) : null;
        using var large = new SKFont(typeface ?? bold, 30);
        using var medium = new SKFont(typeface ?? bold, 17);
        using var small = new SKFont(typeface ?? regular, 15);
        var rows = new List<(string Text, SKFont Font, SKColor Color, float Height)>();
        void Add(string? text, SKFont font, SKColor color, float height, int limit)
        {
            if (!string.IsNullOrWhiteSpace(text)) rows.AddRange(Wrap(text, font, limit).Select(line => (line, font, color, height)));
        }
        Add(Headline, large, Color, 36, 2);
        Add(Name, medium, Text, 23, 2);
        Add(Detail, small, Text, 21, 4);
        Add(Worth, small, Dim, 21, 2);

        var height = rows.Sum(r => r.Height) + 2 * Padding - 4;
        var bitmap = new SKBitmap(new SKImageInfo((int)MathF.Ceiling(Width * scale), (int)MathF.Ceiling(height * scale), SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(scale);
        using var paint = new SKPaint { IsAntialias = true };
        using var shape = new SKRoundRect(new SKRect(0, 0, Width, height), 8);
        canvas.ClipRoundRect(shape, SKClipOperation.Intersect, true);
        paint.Color = Back;
        canvas.DrawRect(0, 0, Width, height, paint);
        paint.Color = Color;
        canvas.DrawRect(0, 0, Edge, height, paint);
        float y = Padding - 4;
        foreach (var row in rows)
        {
            paint.Color = row.Color;
            canvas.DrawText(row.Text, Edge + Padding, y + row.Height * .76f, SKTextAlign.Left, row.Font, paint);
            y += row.Height;
        }
        return bitmap;
    }

    private static List<string> Wrap(string text, SKFont font, int limit)
    {
        const float room = Width - Edge - 2 * Padding;
        var lines = new List<string>();
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (lines.Count > 0 && font.MeasureText($"{lines[^1]} {word}") <= room) { lines[^1] += " " + word; continue; }
            if (lines.Count < limit) { lines.Add(word); continue; }
            while (lines[^1].Length > 1 && font.MeasureText(lines[^1] + "…") > room) lines[^1] = lines[^1][..^1];
            lines[^1] += "…";
            break;
        }
        return lines;
    }
}
