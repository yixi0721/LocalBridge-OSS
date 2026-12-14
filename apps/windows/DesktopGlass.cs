using System.Runtime.InteropServices;
using System.Numerics;
using global::Windows.UI.Composition;
using global::Windows.UI.Composition.Desktop;
using WinRT;
using System;

namespace LocalBridge.Windows;

// Keep the compositor on the WPF dispatcher. A geometric clip avoids the square
// backdrop produced by accent policies on layered windows.
internal sealed class DesktopGlass : IDisposable
{
    [ComImport, Guid("29E691FA-4567-4DCA-B319-D0F207EB6807"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopInterop
    {
        void CreateDesktopWindowTarget(nint window, bool topmost, out nint target);
    }

    [StructLayout(LayoutKind.Sequential)]
    private record struct Options(int Size, int ThreadType, int ApartmentType);
    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(Options options, out nint controller);
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, in int value, int size);

    private readonly DesktopWindowTarget target;
    private readonly Compositor compositor;
    private readonly SpriteVisual visual;
    private readonly CompositionRoundedRectangleGeometry shape;
    private static global::Windows.System.DispatcherQueueController? queue;
    private readonly CompositionBackdropBrush brush;
    private readonly CompositionGeometricClip clip;

    public static DesktopGlass? TryCreate(nint window)
    {
        try { return new DesktopGlass(window); }
        catch (Exception error) when (error is ExternalException or ArgumentException or InvalidCastException
            or NotSupportedException or UnauthorizedAccessException or TypeLoadException or DllNotFoundException
            or EntryPointNotFoundException)
        {
            // DWM can reject the backdrop even on Windows 11, e.g. E_INVALIDARG
            // becomes ArgumentException via ThrowExceptionForHR. Keep the WPF surface.
            return null;
        }
    }

    public DesktopGlass(nint window)
    {
        if (queue is null && global::Windows.System.DispatcherQueue.GetForCurrentThread() is null)
        {
            // DQTYPE_THREAD_CURRENT, DQTAT_COM_STA
            Marshal.ThrowExceptionForHR(CreateDispatcherQueueController(new(12, 2, 2), out var controller));
            try { queue = global::Windows.System.DispatcherQueueController.FromAbi(controller); }
            finally { Marshal.Release(controller); }
        }
        Marshal.ThrowExceptionForHR(DwmSetWindowAttribute(window, 17, 1, 4)); // DWMWA_USE_HOSTBACKDROPBRUSH
        compositor = new Compositor();
        compositor.As<IDesktopInterop>().CreateDesktopWindowTarget(window, false, out var raw);
        try { target = DesktopWindowTarget.FromAbi(raw); }
        finally { Marshal.Release(raw); }
        visual = compositor.CreateSpriteVisual();
        visual.Brush = brush = compositor.CreateHostBackdropBrush();
        shape = compositor.CreateRoundedRectangleGeometry();
        visual.Clip = clip = compositor.CreateGeometricClip(shape);
        target.Root = visual;
    }

    public void Update(float x, float y, float width, float height, float radius, float opacity)
    {
        visual.Offset = new Vector3(x, y, 0);
        visual.Opacity = opacity;
        visual.Size = shape.Size = new Vector2(width, height);
        shape.CornerRadius = new Vector2(radius);
    }

    public void Dispose()
    {
        target.Root = null;
        target.Dispose();
        visual.Dispose();
        clip.Dispose();
        shape.Dispose();
        brush.Dispose();
        compositor.Dispose();
    }
}
