using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace TarkovConnector.App;

/// <summary>A system-wide key, registered with Windows. It doesn't watch any other keys.</summary>
public static partial class Hotkey
{
    private const uint NoRepeat = 0x4000, HotkeyMessage = 0x0312, QuitMessage = 0x0012, F1 = 0x70;
    private const int AlreadyRegistered = 1409;

    // F12 is reserved by Windows for debuggers.
    public static IReadOnlyList<string> Keys { get; } = [.. Enumerable.Range(1, 11).Select(n => $"F{n}")];

    /// <summary>Calls back on each press, until cancelled. The callback holds up further presses, so it must be quick.</summary>
    [SupportedOSPlatform("windows")]
    public static Task ListenAsync(string key, Action pressed, CancellationToken ct)
    {
        var started = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Windows delivers hotkeys to the thread that registered them, so it needs one of its own.
        var thread = new Thread(() =>
        {
            try
            {
                SetThreadDpiAwarenessContext(-4); // Per monitor: gives real pixels whatever the display scaling.
                PeekMessage(out _, 0, 0, 0, 0); // Creates the queue, so that a quit message can't be missed.
                if (!RegisterHotKey(0, 1, NoRepeat, F1 + (uint)int.Parse(key.AsSpan(1)) - 1))
                {
                    var error = Marshal.GetLastPInvokeError();
                    throw new InvalidOperationException(error == AlreadyRegistered
                        ? $"another program already uses {key}. Pick a different key." : new Win32Exception(error).Message);
                }
                try
                {
                    var id = GetCurrentThreadId();
                    using var stop = ct.Register(() => PostThreadMessage(id, QuitMessage, 0, 0));
                    started.SetResult(finished.Task);
                    while (GetMessage(out var message, 0, 0, 0) > 0)
                        if (message.Id == HotkeyMessage) pressed();
                }
                finally { UnregisterHotKey(0, 1); }
                finished.TrySetResult();
            }
            catch (Exception e)
            {
                started.TrySetException(e);
                finished.TrySetException(e);
            }
        }) { IsBackground = true, Name = "Scan key" };
        thread.Start();
        return started.Task.GetAwaiter().GetResult();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message { public nint Window; public uint Id; public nuint W; public nint L; public uint Time; public int X, Y; public uint Private; }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(nint window, int id, uint modifiers, uint key);
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(nint window, int id);
    [LibraryImport("user32.dll", EntryPoint = "GetMessageW")]
    private static partial int GetMessage(out Message message, nint window, uint first, uint last);
    [LibraryImport("user32.dll", EntryPoint = "PeekMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PeekMessage(out Message message, nint window, uint first, uint last, uint remove);
    [LibraryImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostThreadMessage(uint thread, uint message, nuint w, nint l);
    [LibraryImport("user32.dll")]
    private static partial nint SetThreadDpiAwarenessContext(nint context);
    [LibraryImport("kernel32.dll")]
    private static partial uint GetCurrentThreadId();
}
