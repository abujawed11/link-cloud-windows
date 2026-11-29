using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace LinkCloudPlayer.Views;

/// <summary>
/// A plain native child window for libvlc to render video into
/// (<c>MediaPlayer.Hwnd = surface.Handle</c>).
///
/// Replaces LibVLCSharp.WPF's VideoView, which always creates an extra
/// top-level "ForegroundWindow" (for WPF content over the video, which this
/// app doesn't use: all player UI is in PlayerControlsWindow) and shows it
/// *activated* when the player loads. That briefly deactivated the main
/// window every time a video started, so the title bar visibly blinked.
/// A child window can't take activation, and its class paints black, so
/// there's no flash of any other colour before the first video frame.
/// </summary>
internal sealed class VideoSurface : HwndHost
{
    private const string ClassName = "LinkCloudPlayer.VideoSurface";
    private static readonly object Gate = new();
    private static bool _classRegistered;

    protected override HandleRef BuildWindowCore(HandleRef hwndParent)
    {
        EnsureClassRegistered();
        var hwnd = CreateWindowExW(0, ClassName, "",
            WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            0, 0, 0, 0, hwndParent.Handle, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new HandleRef(this, hwnd);
    }

    protected override void DestroyWindowCore(HandleRef hwnd) => DestroyWindow(hwnd.Handle);

    private static void EnsureClassRegistered()
    {
        lock (Gate)
        {
            if (_classRegistered) return;
            var wc = new WNDCLASSEXW
            {
                cbSize = Marshal.SizeOf<WNDCLASSEXW>(),
                // No managed window procedure needed (nothing to keep alive
                // for the GC): the default one, straight from user32.
                lpfnWndProc = GetProcAddress(GetModuleHandleW("user32.dll"), "DefWindowProcW"),
                hInstance = GetModuleHandleW(null),
                hbrBackground = GetStockObject(BLACK_BRUSH),
                lpszClassName = ClassName,
            };
            if (RegisterClassExW(ref wc) == 0 && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
                throw new Win32Exception(Marshal.GetLastWin32Error());
            _classRegistered = true;
        }
    }

    // ── Win32 ──

    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int BLACK_BRUSH = 4;
    private const int ERROR_CLASS_ALREADY_EXISTS = 1410;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public int cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int obj);
}
