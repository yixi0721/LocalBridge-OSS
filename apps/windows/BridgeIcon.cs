using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;

namespace LocalBridge.Windows;

internal enum Glyph
{
    Home, Transfer, Devices, Settings, Add, Phone, File, Folder, Text, Arrow, Photo, Check, Close, Qr
}

internal static class BridgeIcon
{
    private static readonly IReadOnlyDictionary<Glyph, Geometry> Paths = new Dictionary<Glyph, string>
    {
        [Glyph.Home] = "M3,11 L12,4 21,11 M5.5,10 V20 H10 V15 H14 V20 H18.5 V10",
        [Glyph.Transfer] = "M4,8 H20 M16,4 L20,8 16,12 M20,16 H4 M8,12 L4,16 8,20",
        [Glyph.Devices] = "M3,5 H17 V16 H3 Z M7,20 H13 M10,16 V20 M20,9 H22 V20 H18 V18",
        [Glyph.Settings] = "M4,6 H20 M4,12 H20 M4,18 H20 M8,3 V9 M16,9 V15 M10,15 V21",
        [Glyph.Add] = "M12,4 V20 M4,12 H20",
        [Glyph.Phone] = "M8,3 H16 Q18,3 18,5 V19 Q18,21 16,21 H8 Q6,21 6,19 V5 Q6,3 8,3 M11,17 H13",
        [Glyph.File] = "M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M9,13 H16 M9,17 H16",
        [Glyph.Folder] = "M3,7 Q3,5 5,5 H10 L12,8 H19 Q21,8 21,10 V18 Q21,20 19,20 H5 Q3,20 3,18 Z",
        [Glyph.Text] = "M4,5 H20 V16 H10 L5,20 V16 H4 Z M8,9 H16 M8,12 H13",
        [Glyph.Arrow] = "M8,5 L15,12 8,19",
        [Glyph.Photo] = "M4,4 H20 V20 H4 Z M4,16 L9,11 13,15 16,12 20,16 M15,8 H16",
        [Glyph.Check] = "M5,12 L10,17 19,7",
        [Glyph.Close] = "M6,6 L18,18 M18,6 L6,18",
        [Glyph.Qr] = "M4,4 H9 V9 H4 Z M15,4 H20 V9 H15 Z M4,15 H9 V20 H4 Z M15,15 H17 V17 H20 V20 H15 Z",
    }.ToDictionary(item => item.Key, item => Geometry.Parse(item.Value));

    public static FrameworkElement Draw(Glyph icon, string brushKey, double size = 20)
    {
        var path = new Path
        {
            Data = Paths[icon], StrokeThickness = 1.55, StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round,
        };
        if (brushKey == "White") path.Stroke = Brushes.White;
        else path.SetResourceReference(Shape.StrokeProperty, brushKey);
        return new System.Windows.Controls.Viewbox
        {
            Width = size, Height = size,
            Child = new System.Windows.Controls.Canvas { Width = 24, Height = 24, Children = { path } },
            VerticalAlignment = VerticalAlignment.Center,
        };
    }
}
