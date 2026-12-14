using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace LocalBridge.Windows;

internal sealed class WindowsTray : IDisposable
{
    private readonly Icon _icon;
    private readonly Forms.NotifyIcon _notification;
    private readonly BridgeMenu _menu;
    // Give the WPF menu keyboard focus even on a tray-only launch. Never show the main
    // window or steal focus from the user's app just to construct the tray icon.
    private readonly Window _anchor = new()
    {
        Width = 1, Height = 1, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
        Background = System.Windows.Media.Brushes.Transparent, AllowsTransparency = true,
        ShowInTaskbar = false, Topmost = true,
    };

    public WindowsTray(MainWindow window, Action open, Action exit)
    {
        _icon = CreateIcon(window.BrandMark);
        _menu = new BridgeMenu(window, _anchor,
            ("打开 LocalBridge", "tray-menu-open", open),
            ("退出", "tray-menu-exit", exit));
        _anchor.Deactivated += (_, _) => _menu.IsOpen = false;
        _menu.Closed += (_, _) => { if (_anchor.IsVisible) _anchor.Hide(); };
        _notification = new Forms.NotifyIcon
        {
            Icon = _icon, Text = "LocalBridge", Visible = true,
        };
        _notification.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) open();
            else if (e.Button == Forms.MouseButtons.Right) OpenMenu(OrbDesktop.CursorPosition());
        };
    }

    private void OpenMenu(System.Windows.Point screenPixel)
    {
        var handle = new WindowInteropHelper(_anchor).EnsureHandle();
        OrbDesktop.Center(handle, screenPixel, 1, 1);
        _anchor.Show();
        _anchor.Activate();
        _menu.IsOpen = true;
    }

    private static Icon CreateIcon(ImageSource mark)
    {
        const int size = 32;
        var visual = new DrawingVisual();
        using (var drawing = visual.RenderOpen()) drawing.DrawImage(mark, new Rect(0, 0, size, size));
        var surface = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        surface.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(surface));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        stream.Position = 0;
        using var bitmap = new Bitmap(stream);
        var handle = bitmap.GetHicon();
        try
        {
            using var icon = Icon.FromHandle(handle);
            return (Icon)icon.Clone();
        }
        finally { DestroyIcon(handle); }
    }

    public void Dispose()
    {
        _notification.Dispose();
        _menu.IsOpen = false;
        _anchor.Close();
        _icon.Dispose();
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
