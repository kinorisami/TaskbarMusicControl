
using System.Runtime.InteropServices;
using System.Text;

namespace TaskbarMusicControls.Interop;

public static class NativeMethods
{
    public delegate bool EnumWindowsProc(
        IntPtr hwnd,
        IntPtr lParam
    );

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(
        EnumWindowsProc callback,
        IntPtr lParam
    );

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(
        IntPtr hwnd,
        StringBuilder className,
        int maxCount
    );

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindow(
        IntPtr hwnd
    );

    /// <summary>ShowWindow() command that restores a minimized window.</summary>
    public const int SwRestore = 9;

    /// <summary>ShowWindow() command that shows a hidden window.</summary>
    public const int SwShow = 5;

    /// <summary>ShowWindow() command that hides a window (what a player does when it goes to the tray).</summary>
    public const int SwHide = 0;

    /// <summary>GetWindow() flag for the owner window.</summary>
    public const uint GwOwner = 4;

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(
        IntPtr hwnd,
        out uint processId);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(
        IntPtr hwnd,
        uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(
        IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindowVisible(
        IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    public struct WindowRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public readonly long Area =>
            (long)Math.Max(0, Right - Left) * Math.Max(0, Bottom - Top);
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(
        IntPtr hwnd,
        out WindowRect rect);

    /// <summary>A point in screen pixels.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct NativePoint
    {
        public int X;
        public int Y;
    }

    /// <summary>
    /// The current mouse position in screen pixels. The drag events carry the
    /// position of the drop, not of the pointer, so this is the only way to
    /// tell where the pointer is while a drag hovers the widget.
    /// </summary>
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(
        out NativePoint point);

    /// <summary>The virtual key code of the left mouse button.</summary>
    public const int VirtualKeyLeftButton = 0x01;

    /// <summary>
    /// The state of a virtual key. The high bit tells whether the key is
    /// down right now, which is the only way to follow a drag that another
    /// application started: its mouse messages never reach this process.
    /// </summary>
    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(
        int virtualKey);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(
        IntPtr hwnd
    );

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(
        IntPtr hwnd,
        int command
    );

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(
        IntPtr hwnd
    );

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern IntPtr SetFocus(IntPtr hwnd);
}
