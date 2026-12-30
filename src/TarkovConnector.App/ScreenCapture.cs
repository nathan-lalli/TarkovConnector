using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using TarkovConnector.Vision;

namespace TarkovConnector.App;

/// <summary>Takes an ordinary Windows screenshot of the monitor the mouse pointer is on. The pointer itself isn't in it.</summary>
[SupportedOSPlatform("windows")]
public static partial class ScreenCapture
{
    private const uint NearestMonitor = 2, CopySource = 0x00CC0020;
    private const nint PerMonitor = -4;

    /// <returns>The picture and where the pointer is in it.</returns>
    public static (Raster Screen, int X, int Y) UnderCursor()
    {
        var (x, y) = Pointer();
        return At(x, y);
    }

    /// <summary>Where the pointer is on the desktop, in real pixels.</summary>
    public static (int X, int Y) Pointer()
    {
        var before = SetThreadDpiAwarenessContext(PerMonitor);
        try { Check(GetCursorPos(out var cursor)); return (cursor.X, cursor.Y); }
        finally { SetThreadDpiAwarenessContext(before); }
    }

    /// <summary>The monitor that shows a point of the desktop, in real pixels.</summary>
    public static (int Left, int Top, int Width, int Height) MonitorAt(int x, int y)
    {
        var before = SetThreadDpiAwarenessContext(PerMonitor);
        try { return Bounds(new Point { X = x, Y = y }); }
        finally { SetThreadDpiAwarenessContext(before); }
    }

    private static (int Left, int Top, int Width, int Height) Bounds(Point point)
    {
        var info = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        Check(GetMonitorInfo(MonitorFromPoint(point, NearestMonitor), ref info));
        var m = info.Monitor;
        return (m.Left, m.Top, m.Right - m.Left, m.Bottom - m.Top);
    }

    /// <summary>Takes a picture of the monitor that shows a point of the desktop.</summary>
    /// <returns>The picture and where the point is in it.</returns>
    public static (Raster Screen, int X, int Y) At(int x, int y)
    {
        // Without this, Windows gives scaled coordinates when display scaling is on.
        var before = SetThreadDpiAwarenessContext(PerMonitor);
        try { return Capture(new Point { X = x, Y = y }); }
        finally { SetThreadDpiAwarenessContext(before); }
    }

    private static (Raster Screen, int X, int Y) Capture(Point cursor)
    {
        var (left, top, width, height) = Bounds(cursor);

        var desktop = GetDC(0);
        Check(desktop != 0);
        nint memory = 0, bitmap = 0;
        try
        {
            memory = CreateCompatibleDC(desktop);
            // A negative height asks for the top row first.
            var header = new BitmapHeader { Size = (uint)Marshal.SizeOf<BitmapHeader>(), Width = width, Height = -height, Planes = 1, Bits = 32 };
            bitmap = CreateDIBSection(desktop, ref header, 0, out var pixels, 0, 0);
            Check(memory != 0 && bitmap != 0);
            var previous = SelectObject(memory, bitmap);
            Check(BitBlt(memory, 0, 0, width, height, desktop, left, top, CopySource));
            GdiFlush();
            var copy = new byte[width * height * 4];
            Marshal.Copy(pixels, copy, 0, copy.Length);
            SelectObject(memory, previous);
            return (Raster.FromBgra(copy, width, height, width * 4), cursor.X - left, cursor.Y - top);
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, desktop);
        }
    }

    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public uint Size; public Rect Monitor, Work; public uint Flags; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, Bits; public uint Compression, ImageSize;
        public int XPerMeter, YPerMeter; public uint Used, Important;
    }

    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32.dll")]
    private static partial nint MonitorFromPoint(Point point, uint flags);
    [LibraryImport("user32.dll", EntryPoint = "GetMonitorInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint window);
    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint window, nint context);
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint context);
    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateDIBSection(nint context, ref BitmapHeader header, uint usage, out nint pixels, nint section, uint offset);
    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint context, nint obj);
    [LibraryImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool BitBlt(nint to, int x, int y, int width, int height, nint from, int fromX, int fromY, uint operation);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GdiFlush();
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint context);
}
