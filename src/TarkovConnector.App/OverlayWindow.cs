using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using SkiaSharp;

namespace TarkovConnector.App;

/// <summary>
/// An ordinary Windows window that shows a picture on top of everything for a while. It has no connection to the game,
/// never takes the focus and lets every click through. It only exists while a picture is showing.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed unsafe partial class OverlayWindow : IDisposable
{
    private const uint Popup = 0x80000000, Topmost = 0x8, ClickThrough = 0x20, ToolWindow = 0x80, Layered = 0x80000, NoActivate = 0x08000000;
    private const uint Wake = 0x8000, Quit = 0x0012, Timer = 0x0113, UseAlpha = 2;
    private const int ShowWithoutFocus = 4;
    private const byte Opacity = 238;

    private readonly ConcurrentQueue<Action> _work = new();
    private readonly Action<Exception> _failed;
    private readonly Thread _thread;
    private uint _threadId;
    private nint _window;
    private int _alpha;

    /// <summary>The window's handle, or 0 while nothing is showing.</summary>
    public nint Handle => Volatile.Read(ref _window);

    /// <param name="failed">Told about problems, on the window's own thread.</param>
    public OverlayWindow(Action<Exception> failed)
    {
        _failed = failed;
        using var ready = new ManualResetEventSlim();
        // Windows ties a window to the thread that made it, so it gets one of its own.
        _thread = new Thread(() =>
        {
            SetThreadDpiAwarenessContext(-4);
            PeekMessage(out _, 0, 0, 0, 0); // Creates the queue, so that no message can be missed.
            _threadId = GetCurrentThreadId();
            ready.Set();
            while (GetMessage(out var message, 0, 0, 0) > 0)
            {
                try
                {
                    if (message.Id == Wake) while (_work.TryDequeue(out var work)) work();
                    else if (message.Id == Timer && message.Window == _window) Fade();
                    else DispatchMessage(in message);
                }
                catch (Exception e) { Close(); _failed(e); }
            }
            Close();
        }) { IsBackground = true, Name = "Overlay" };
        _thread.Start();
        ready.Wait();
    }

    /// <summary>Replaces whatever is showing. Takes ownership of the picture.</summary>
    public void Show(SKBitmap picture, int x, int y, TimeSpan time) => Post(() =>
    {
        using (picture)
        {
            if (_window == 0)
            {
                Volatile.Write(ref _window, CreateWindowEx(Topmost | ClickThrough | ToolWindow | Layered | NoActivate, "Static", "", Popup, x, y, picture.Width, picture.Height, 0, 0, 0, 0));
                Check(_window != 0);
            }
            Paint(picture, x, y);
            ShowWindow(_window, ShowWithoutFocus);
            Check(SetTimer(_window, 1, (uint)time.TotalMilliseconds, 0) != 0);
        }
    });

    /// <summary>Takes the picture off the screen before returning, so that a screenshot won't include it.</summary>
    public void Hide()
    {
        if (Handle == 0 && _work.IsEmpty) return;
        var done = new ManualResetEventSlim(); // Not disposed: the window may still set it after a timeout.
        Post(() => { Close(); done.Set(); });
        if (done.Wait(200)) DwmFlush();
    }

    public void Dispose()
    {
        PostThreadMessage(_threadId, Quit, 0, 0);
        _thread.Join(1000);
    }

    private void Post(Action work)
    {
        _work.Enqueue(work);
        PostThreadMessage(_threadId, Wake, 0, 0);
    }

    private void Fade()
    {
        _alpha -= 24;
        var blend = new Blend { Alpha = (byte)Math.Max(0, _alpha), Format = 1 };
        // Without a working fade it simply disappears.
        if (_alpha <= 0 || !UpdateLayeredWindow(_window, 0, null, null, 0, null, 0, &blend, UseAlpha) || SetTimer(_window, 1, 30, 0) == 0) Close();
    }

    private void Close()
    {
        if (_window == 0) return;
        DestroyWindow(_window); // Its timer goes with it.
        Volatile.Write(ref _window, 0);
    }

    private void Paint(SKBitmap picture, int x, int y)
    {
        nint memory = 0, bitmap = 0;
        try
        {
            memory = CreateCompatibleDC(0);
            // A negative height puts the top row first, as in the picture.
            var header = new BitmapHeader { Size = (uint)sizeof(BitmapHeader), Width = picture.Width, Height = -picture.Height, Planes = 1, Bits = 32 };
            bitmap = CreateDIBSection(memory, in header, 0, out var pixels, 0, 0);
            Check(memory != 0 && bitmap != 0);
            var length = picture.Width * picture.Height * 4;
            Buffer.MemoryCopy((void*)picture.GetPixels(), (void*)pixels, length, length);
            var previous = SelectObject(memory, bitmap);
            var (at, size, from) = (new Point { X = x, Y = y }, new Point { X = picture.Width, Y = picture.Height }, new Point());
            var blend = new Blend { Alpha = Opacity, Format = 1 };
            var painted = UpdateLayeredWindow(_window, 0, &at, &size, memory, &from, 0, &blend, UseAlpha);
            var error = Marshal.GetLastPInvokeError();
            SelectObject(memory, previous);
            if (!painted) throw new Win32Exception(error);
            _alpha = Opacity;
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
        }
    }

    private static void Check(bool ok) { if (!ok) throw new Win32Exception(Marshal.GetLastPInvokeError()); }

    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Blend { public byte Operation, Flags, Alpha, Format; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Window; public uint Id; public nuint W; public nint L; public uint Time; public int X, Y; public uint Private; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, Bits; public uint Compression, ImageSize;
        public int XPerMeter, YPerMeter; public uint Used, Important;
    }

    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("user32.dll", EntryPoint = "CreateWindowExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateWindowEx(uint extended, string kind, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint module, nint data);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DestroyWindow(nint window);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint window, int how);
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateLayeredWindow(nint window, nint screen, Point* at, Point* size, nint source, Point* from, uint key, Blend* blend, uint flags);
    [LibraryImport("user32.dll", SetLastError = true)]
    private static partial nuint SetTimer(nint window, nuint id, uint milliseconds, nint callback);
    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessage(out Message message, nint window, uint first, uint last);
    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static partial nint DispatchMessage(in Message message);
    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessage(uint thread, uint message, nuint w, nint l);
    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
    [LibraryImport("dwmapi.dll")]
    private static partial int DwmFlush();
    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint context);
    [LibraryImport("gdi32.dll", SetLastError = true)]
    private static partial nint CreateDIBSection(nint context, in BitmapHeader header, uint usage, out nint pixels, nint section, uint offset);
    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint context, nint obj);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);
    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint context);
}
