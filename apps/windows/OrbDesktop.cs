using System.Runtime.InteropServices;
using System.Text;
using System.Windows;

namespace LocalBridge.Windows;

// Window placement and stored anchors use screen pixels. WPF layout uses DIPs.
internal static class OrbDesktop
{
    [StructLayout(LayoutKind.Sequential)]
    private record struct Pixel(int X, int Y);
    [StructLayout(LayoutKind.Sequential)]
    private struct Bounds { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Bounds Screen, Work; public int Flags; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Pixel point);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Pixel point, int flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] internal static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint window);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowStyle(nint window, int index);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Bounds rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int length);
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int w, int h, int flags);

    public static Point CursorPosition()
    {
        GetCursorPos(out var point);
        return new Point(point.X, point.Y);
    }

    private static MonitorInfo Monitor(Point point)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        GetMonitorInfo(MonitorFromPoint(new((int)point.X, (int)point.Y), 2), ref info);
        return info;
    }

    public static Rect WorkArea(Point point)
    {
        var area = Monitor(point).Work;
        return new Rect(area.Left, area.Top, area.Right - area.Left, area.Bottom - area.Top);
    }

    public static void Center(nint hwnd, Point point, double width, double height) =>
        SetWindowPos(hwnd, 0, (int)Math.Round(point.X - width / 2), (int)Math.Round(point.Y - height / 2),
            0, 0, 0x0015); // NOSIZE | NOZORDER | NOACTIVATE

    public static bool FullScreen(Point point, nint window)
    {
        if (window == 0 || !GetWindowRect(window, out var rect)) return false;
        return CoversMonitor(window, rect, Monitor(point).Screen);
    }

    public static bool ForegroundFullScreen()
    {
        var window = GetForegroundWindow();
        if (window == 0 || !GetWindowRect(window, out var rect)) return false;
        var center = new Point(rect.Left + (rect.Right - rect.Left) / 2d, rect.Top + (rect.Bottom - rect.Top) / 2d);
        return CoversMonitor(window, rect, Monitor(center).Screen);
    }

    private static bool CoversMonitor(nint window, Bounds rect, Bounds screen)
    {
        // With an auto-hidden taskbar even a normal maximized window can cover the monitor.
        const int caption = 0x00C00000;
        if (IsZoomed(window) && (GetWindowStyle(window, -16) & caption) == caption) return false;
        if (rect.Left > screen.Left || rect.Top > screen.Top ||
            rect.Right < screen.Right || rect.Bottom < screen.Bottom) return false;
        var name = new StringBuilder(128);
        GetClassName(window, name, name.Capacity);
        return name.ToString() is not ("Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd");
    }
}
