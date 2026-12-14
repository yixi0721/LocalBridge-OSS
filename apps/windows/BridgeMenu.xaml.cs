using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace LocalBridge.Windows;

public partial class BridgeMenu : ContextMenu
{
    internal BridgeMenu(Window theme, FrameworkElement target, params (string Label, string Id, Action Invoke)[] items)
    {
        InitializeComponent();
        // A popup has its own presentation source, including when the main window is hidden.
        Resources.MergedDictionaries.Add(theme.Resources);
        PlacementTarget = target;
        CustomPopupPlacementCallback = Place;
        foreach (var (label, id, invoke) in items)
        {
            var item = new MenuItem { Header = label };
            AutomationProperties.SetAutomationId(item, id);
            item.Click += (_, _) => invoke();
            Items.Add(item);
        }
    }

    private CustomPopupPlacement[] Place(Size popup, Size target, Point offset)
    {
        // WPF passes device pixels here. Include the shadow in the monitor work-area bounds.
        var origin = PlacementTarget.PointToScreen(default);
        var work = OrbDesktop.WorkArea(new Point(origin.X + target.Width / 2, origin.Y + target.Height / 2));
        var x = origin.X + target.Width;
        if (x + popup.Width > work.Right) x = origin.X - popup.Width;
        var y = origin.Y + (target.Height - popup.Height) / 2;
        x = Math.Clamp(x, work.Left, Math.Max(work.Left, work.Right - popup.Width));
        y = Math.Clamp(y, work.Top, Math.Max(work.Top, work.Bottom - popup.Height));
        return [new CustomPopupPlacement(new Point(x - origin.X, y - origin.Y), PopupPrimaryAxis.None)];
    }
}
