using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace LocalBridge.Windows;

internal static class WindowsTaskbarAttention
{
    private const int ShowWithoutActivation = 4;
    private const uint StopFlashing = 0;
    private const uint FlashTaskbar = 0x00000002;
    private const uint FlashUntilForeground = 0x0000000C;

    public static bool IsForeground(Window window)
    {
        if (!window.IsVisible || window.WindowState == WindowState.Minimized) return false;
        var handle = new WindowInteropHelper(window).Handle;
        return handle != 0 && GetForegroundWindow() == handle;
    }

    public static void RestoreWithoutActivation(Window window)
    {
        if (!window.IsVisible || window.WindowState != WindowState.Minimized) return;

        var handle = new WindowInteropHelper(window).Handle;
        if (handle != 0) ShowWindow(handle, ShowWithoutActivation);
    }

    public static bool Start(Window window) => Flash(window, FlashTaskbar | FlashUntilForeground, uint.MaxValue);

    public static void Stop(Window window) => Flash(window, StopFlashing, 0);

    private static bool Flash(Window window, uint flags, uint count)
    {
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == 0) return false;

        var info = new FlashWindowInfo
        {
            Size = (uint)Marshal.SizeOf<FlashWindowInfo>(),
            Window = handle,
            Flags = flags,
            Count = count,
            Timeout = 0,
        };
        // The native result reports whether the caption was active before the call.
        FlashWindowEx(ref info);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FlashWindowInfo
    {
        public uint Size;
        public nint Window;
        public uint Flags;
        public uint Count;
        public uint Timeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint window, int command);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FlashWindowInfo info);
}
