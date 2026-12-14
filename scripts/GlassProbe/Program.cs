using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using LocalBridge.Windows;
using Drawing = System.Drawing;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        if (!WindowsPlatform.IsWindows11)
        {
            Console.WriteLine("The native desktop backdrop probe requires Windows 11.");
            return 0;
        }

        var app = new Application();
        var pattern = new Canvas();
        var test = new Window
        {
            Title = "LocalBridge · Glass probe", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            Topmost = true, Left = 140, Top = 140, Width = 420, Height = 210, Content = pattern,
        };
        var lens = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Topmost = true, ShowInTaskbar = false,
            Left = 278, Top = 173, Width = 144, Height = 144, Background = Brushes.Transparent,
        };
        test.Loaded += async (_, _) =>
        {
            lens.Owner = test;
            lens.Show();
            var output = Directory.CreateDirectory(Path.Combine("artifacts", "module-03"));
            var diameter = (float)(144 * VisualTreeHelper.GetDpi(lens).DpiScaleX);
            DrawPattern(pattern, false);
            await Task.Delay(650);
            Capture(test, output, "plain");
            using (var glass = new DesktopGlass(new WindowInteropHelper(lens).Handle))
            {
                glass.Update(0, 0, diameter, diameter, diameter / 2, 1);
                await Task.Delay(650);
                Capture(test, output, "blur");
                DrawPattern(pattern, true);
                await Task.Delay(650);
                Capture(test, output, "reversed");
            }
            app.Shutdown();
        };
        return app.Run(test);
    }

    private static void DrawPattern(Canvas pattern, bool reversed)
    {
        pattern.Children.Clear();
        for (int i = 0; i < 105; i++)
        {
            var stripe = new System.Windows.Shapes.Rectangle
            {
                Width = 4, Height = 210,
                Fill = i % 2 == 1 ? Brushes.White : (i < 52) ^ reversed ? Brushes.RoyalBlue : Brushes.Coral,
            };
            Canvas.SetLeft(stripe, i * 4);
            pattern.Children.Add(stripe);
        }
    }

    private static void Capture(Window test, DirectoryInfo output, string label)
    {
        var start = test.PointToScreen(new Point(10, 10));
        var end = test.PointToScreen(new Point(410, 200));
        using var image = new Drawing.Bitmap((int)(end.X - start.X), (int)(end.Y - start.Y));
        using var graphics = Drawing.Graphics.FromImage(image);
        graphics.CopyFromScreen((int)start.X, (int)start.Y, 0, 0, image.Size);
        // Reject occlusion rather than saving pixels from an unrelated window.
        if (image.GetPixel(0, 0).ToArgb() != Drawing.Color.White.ToArgb() &&
            image.GetPixel(0, 0).ToArgb() != Drawing.Color.RoyalBlue.ToArgb() &&
            image.GetPixel(0, 0).ToArgb() != Drawing.Color.Coral.ToArgb())
            throw new InvalidOperationException("Keep the test pattern unobstructed.");
        image.Save(Path.Combine(output.FullName, label + ".png"), Drawing.Imaging.ImageFormat.Png);
    }
}
