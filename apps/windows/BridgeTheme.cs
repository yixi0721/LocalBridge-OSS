using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Microsoft.Win32;

namespace LocalBridge.Windows;

internal enum AppearanceMode { System, Light, Dark }

internal static class BridgeTheme
{
    // Keep these surface roles synchronized with design/README.md and Android BridgeTheme.
    private static readonly (string Key, string Light, string Dark)[] Palette =
    [
        ("Canvas", "#F5F5F7", "#1C1C1E"),
        ("Rail", "#C9F8FAFF", "#CD22242A"),
        ("Surface", "#FFFFFF", "#262629"),
        ("Ink", "#17181D", "#F2F3F6"),
        ("Muted", "#5D626D", "#ABB0BC"),
        ("Edge", "#DFE3EA", "#3C3D45"),
        ("Control", "#EEF1F6", "#32343C"),
        ("Highlight", "#21007AFF", "#55A6BCFF"),
        ("Accent", "#007AFF", "#007AFF"),
        ("Action", "#0065D7", "#0065D7"),
        ("Tint", "#E7F2FF", "#263952"),
        ("AccentInk", "#005EC4", "#92C5FF"),
        ("Hero", "#F8FBFF", "#232A35"),
        ("HeroEnd", "#D8E9FF", "#213852"),
        ("Online", "#187849", "#6CDB9C"),
        ("Error", "#BA3848", "#FF919B"),
        ("Scrim", "#70212731", "#99090B10"),
        // Windows vertical scroll bars.
        ("ScrollGrip", "#A4ADB9", "#ABB0BC"),
        ("ScrollGripPressed", "#8B99AB", "#ACB9C9"),
    ];

    public static void Apply(Window window, AppearanceMode mode, bool animate)
    {
        var systemDark = Registry.GetValue(
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize",
            "AppsUseLightTheme", 1) is 0;
        var dark = mode == AppearanceMode.Dark || mode == AppearanceMode.System && systemDark;

        foreach (var (key, light, night) in Palette)
        {
            var next = (Color)ColorConverter.ConvertFromString(dark ? night : light);
            if (window.Resources[key] is not SolidColorBrush brush)
            {
                window.Resources[key] = new SolidColorBrush(next);
                continue;
            }

            var previous = brush.Color;
            if (brush.GetAnimationBaseValue(SolidColorBrush.ColorProperty) is Color target && target == next)
                continue;

            var replacement = new SolidColorBrush(next);
            if (animate && SystemParameters.ClientAreaAnimation)
                replacement.BeginAnimation(SolidColorBrush.ColorProperty,
                    new ColorAnimation(previous, next, TimeSpan.FromMilliseconds(210)) { FillBehavior = FillBehavior.Stop });
            window.Resources[key] = replacement;
        }

        if (window.WindowStyle == WindowStyle.None) return;
        var handle = new WindowInteropHelper(window).Handle;
        if (handle == IntPtr.Zero) return;

        if (!WindowsPlatform.IsWindows11)
        {
            // Windows 10 22H2 supports the native light/dark switch, but not the
            // Windows 11 caption palette. Set it before the first frame is drawn.
            if (SetFrameAttribute(handle, 20, dark ? 1 : 0) < 0) return;
            if (!window.IsVisible || window.WindowState == WindowState.Minimized) return;

            // On a live window Windows 10 caches the caption until its active
            // appearance changes. Repaint only the non-client chrome, ending
            // with its real state. No WM_ACTIVATE, focus or window movement.
            const uint wmNcActivate = 0x0086;
            var active = window.IsActive;
            DefWindowProcW(handle, wmNcActivate, active ? 0 : 1, 0);
            DefWindowProcW(handle, wmNcActivate, active ? 1 : 0, 0);
            return;
        }

        // DWM window attributes use Win32 BOOL and COLORREF values.
        SetFrameAttribute(handle, 20, dark ? 1 : 0); // DWMWA_USE_IMMERSIVE_DARK_MODE
        SetFrameAttribute(handle, 35, dark ? 0x2A2422 : 0xFFFAF8); // DWMWA_CAPTION_COLOR
        SetFrameAttribute(handle, 36, dark ? 0xF6F3F2 : 0x1D1817); // DWMWA_TEXT_COLOR
    }

    private static int SetFrameAttribute(IntPtr window, uint attribute, int value) =>
        DwmSetWindowAttribute(window, attribute, in value, sizeof(int));

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, uint attribute, in int value, uint size);
}
