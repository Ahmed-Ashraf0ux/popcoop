using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace PopCoop.Loader;

/// <summary>
/// Real input into the game window, for driving menus during automated runs. Unity's own
/// Input System path is awkward to synthesize from managed code; SendInput plus a forced
/// foreground window is not.
/// </summary>
internal static class Keyboard
{
    private const uint InputKeyboard = 1;
    private const uint InputMouse = 0;
    private const uint KeyUp = 0x0002;
    private const uint MouseLeftDown = 0x0002;
    private const uint MouseLeftUp = 0x0004;
    private static readonly IntPtr TopMost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpShowWindow = 0x0040;

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    /// <summary>Clicks the centre of the window (or a given point inside it).</summary>
    public static bool Click(int x, int y)
    {
        SetCursorPos(x, y);
        Thread.Sleep(110);
        mouse_event(0x0002, 0, 0, 0, UIntPtr.Zero);   // left down
        Thread.Sleep(70);
        mouse_event(0x0004, 0, 0, 0, UIntPtr.Zero);   // left up
        return true;
    }

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    private static IntPtr Handle => System.Diagnostics.Process.GetCurrentProcess().MainWindowHandle;

    /// <summary>Brings the game window forward and reports whether it actually owns focus.</summary>
    public static (bool Focused, string Detail) Focus()
    {
        var handle = Handle;
        if (handle == IntPtr.Zero) return (false, "no main window handle");

        ShowWindow(handle, 9);
        SetWindowPos(handle, TopMost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpShowWindow);
        SetForegroundWindow(handle);
        Thread.Sleep(250);
        var foreground = GetForegroundWindow();
        return (foreground == handle, $"handle={handle} foreground={foreground}");
    }

    /// <summary>Hands the foreground back to another window (used by automated runs so the
    /// game does not keep the user's focus).</summary>
    public static (bool Ok, string Detail) GiveFocus(long hwnd)
    {
        var target = new IntPtr(hwnd);
        var ok = SetForegroundWindow(target);
        return (ok, "SetForegroundWindow(" + hwnd + ")=" + ok);
    }

    /// <summary>
    /// Moves this process's game window off every monitor without activating it, so automated
    /// clients can run while the PC is in use. The window keeps rendering (screenshots still work).
    /// </summary>
    public static (bool Ok, string Detail) MoveOffscreen(int x = -4000, int y = -4000)
    {
        var handle = Handle;
        if (handle == IntPtr.Zero) return (false, "no main window handle");

        const uint swpNoSize = 0x0001;
        const uint swpNoZOrder = 0x0004;
        const uint swpNoActivate = 0x0010;
        var notTopmost = new IntPtr(-2);
        var ok = SetWindowPos(handle, notTopmost, x, y, 0, 0, swpNoSize | swpNoZOrder | swpNoActivate);
        return (ok, $"handle={handle} moved to {x},{y}");
    }

    /// <summary>Reports whether this process owns the foreground window. Used by tests to prove
    /// that background automation does not steal focus.</summary>
    public static bool IsForeground()
    {
        var handle = Handle;
        return handle != IntPtr.Zero && GetForegroundWindow() == handle;
    }

    /// <summary>Press and release a virtual key, e.g. 13 = Enter, 32 = Space, 27 = Escape.</summary>
    public static bool Tap(int virtualKey, int holdMs = 60)
    {
        var down = new[] { new Input { Type = InputKeyboard, VirtualKey = (ushort)virtualKey } };
        var up = new[] { new Input { Type = InputKeyboard, VirtualKey = (ushort)virtualKey, Flags = KeyUp } };
        var sent = SendInput(1, down, Marshal.SizeOf<Input>());
        Thread.Sleep(holdMs);
        sent += SendInput(1, up, Marshal.SizeOf<Input>());
        return sent == 2;
    }

    /// <summary>Clicks the centre of the window (or a given point inside it).</summary>
    public static bool Click(int? x, int? y)
    {
        var handle = Handle;
        if (handle == IntPtr.Zero) return false;
        GetWindowRect(handle, out var rect);
        var px = x ?? (rect.Left + rect.Right) / 2;
        var py = y ?? (rect.Top + rect.Bottom) / 2;
        SetCursorPos(px, py);
        Thread.Sleep(120);
        var down = new[] { new Input { Type = InputMouse, VirtualKey = 0, Flags = MouseLeftDown } };
        var up = new[] { new Input { Type = InputMouse, VirtualKey = 0, Flags = MouseLeftUp } };
        var sent = SendInput(1, down, Marshal.SizeOf<Input>());
        Thread.Sleep(80);
        sent += SendInput(1, up, Marshal.SizeOf<Input>());
        return sent == 2;
    }
}
