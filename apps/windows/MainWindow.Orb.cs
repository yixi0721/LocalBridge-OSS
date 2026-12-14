using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace LocalBridge.Windows;

public partial class MainWindow
{
    private OrbWindow? _orb;
    private TextBlock? _orbHeading;
    private string? _previewFolder;
    internal bool Preview => _preview;

    private void SyncOrb()
    {
        if (!_preferences.Orb.Enabled)
        {
            _orb?.Close();
            _orb = null;
            return;
        }
        _orb ??= new OrbWindow(this);
        _orb.Configure(_preferences.Orb, _preferences.Theme);
        if (!_preview) _orb.UpdateFileTransfer(_fileTransfers.FirstOrDefault(item => item.Phase == Connection.TransferPhase.Transferring), null);
    }

    internal void SaveOrb(OrbSettings settings) => SavePreferences(_preferences with { Orb = settings });

    internal void ToggleFromOrb()
    {
        // The orb toggles visibility independently of the user's close-button preference.
        if (IsVisible && WindowState != WindowState.Minimized) Hide();
        else Reveal();
    }

    internal void Reveal(bool settings = false)
    {
        // Showing a maximized window already requests activation. WPF requires ShowActivated in this case.
        if (!IsVisible && WindowState == WindowState.Maximized) Show();
        else
        {
            if (!IsVisible)
            {
                ShowActivated = false;
                try { Show(); }
                finally { ShowActivated = true; }
            }
            if (WindowState == WindowState.Minimized) WindowsTaskbarAttention.RestoreWithoutActivation(this);
            if (!WindowsTaskbarAttention.IsForeground(this)) Activate();
        }
        if (!settings) return;
        // Keep any pending prompt above the requested page until the user answers it.
        Navigate(Page.Settings);
        PageScroll.UpdateLayout();
        if (_orbHeading is not null)
            PageScroll.ScrollToVerticalOffset(LayoutInformation.GetLayoutSlot(_orbHeading).Top);
    }

    internal void RevealDevices()
    {
        Reveal();
        CloseDialog();
        Navigate(Page.Devices);
        ShowPairing();
    }

    internal void SimulateDrop(string target)
    {
        if (!_preview || !OnlineFileTargets().Any(device => device.Id == target)) return;
        _selected = target;
        _transfer = new("示例文件", $"{target} · 演示发送", true);
        _orb?.Present(OrbEvent.Sent);
        Render();
    }

    private void PreviewReceived()
    {
        if (!_preview) return;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LocalBridge", "Preview");
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder, "示例文档.txt");
            if (!File.Exists(file))
            {
                using var writer = new StreamWriter(new FileStream(file, FileMode.CreateNew, FileAccess.Write));
                writer.WriteLine("LocalBridge");
            }
            _previewFolder = folder;
            _transfer = new("示例文档.txt", "演示手机 · 接收", true);
            _orb?.Present(OrbEvent.Received);
            Render();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _orb?.Present(OrbEvent.Failed, "目录不可用");
        }
    }

    internal void OpenPreviewLocation()
    {
        if (!_preview || _previewFolder == null) return;
        try { Process.Start(new ProcessStartInfo(_previewFolder) { UseShellExecute = true }); }
        catch (Win32Exception)
        {
            Reveal();
            ShowMessage("无法打开目录", "请检查示例文件所在目录。");
        }
    }

    private void RenderOrbSettings()
    {
        var settings = _preferences.Orb;
        _orbHeading = Section("桌面悬浮球", 24);
        var panel = new StackPanel();
        Body.Children.Add(Card(panel, 12));

        void Toggle(string name, string id, bool enabled, Action<bool> change)
        {
            var toggle = new ToggleButton
            {
                Content = Label(name, 14), Style = (Style)FindResource("OrbSwitch"),
                IsChecked = enabled, Margin = new Thickness(6, 4, 6, 4),
            };
            AutomationProperties.SetAutomationId(toggle, "orb-" + id);
            AutomationProperties.SetName(toggle, name);
            toggle.Click += (_, _) => change(toggle.IsChecked == true);
            panel.Children.Add(toggle);
        }

        void Options(string name, string id, int[] values, int current, string suffix, Action<int> change)
        {
            var row = new DockPanel { Margin = new Thickness(6, 4, 6, 4) };
            var choices = new StackPanel { Orientation = Orientation.Horizontal };
            DockPanel.SetDock(choices, Dock.Right);
            row.Children.Add(choices);
            foreach (var value in values)
            {
                var active = current == value;
                var button = Button(value + suffix, () => change(value), $"orb-{id}-{value}", null,
                    active ? "Tint" : "Control", active ? "AccentInk" : "Muted");
                button.Margin = new Thickness(6, 0, 0, 0);
                AutomationProperties.SetItemStatus(button, active ? "已选中" : "");
                choices.Children.Add(button);
            }
            var label = Label(name, 14);
            label.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(label);
            panel.Children.Add(row);
        }

        Toggle("显示悬浮球", "enabled", settings.Enabled, on => SaveOrb(settings with { Enabled = on }));
        if (!settings.Enabled) return;
        Options("直径", "size", [44, 56, 72], settings.Diameter, " px", d => SaveOrb(settings with { Diameter = d }));
        Options("不透明度", "opacity", [60, 80, 100], settings.Opacity, "%", a => SaveOrb(settings with { Opacity = a }));
        Toggle("边缘吸附", "snap", settings.Snap, on => SaveOrb(settings with { Snap = on }));
        Toggle("闲置淡化", "fade", settings.Fade, on => SaveOrb(settings with { Fade = on }));
        Toggle("全屏时隐藏", "fullscreen", settings.HideInFullScreen, on => SaveOrb(settings with { HideInFullScreen = on }));
        Toggle("减少动态效果", "motion", settings.ReduceMotion, on => SaveOrb(settings with { ReduceMotion = on }));

        if (!_preview) return;
        Section("悬浮球演示", 24);
        Body.Children.Add(ChoiceCard([
            ("设备上线", false, () => _orb?.Present(OrbEvent.Connected, "演示手机")),
            ("传输中", false, () => ApplyScenario(Scenario.Transferring)),
            ("接收完成", false, PreviewReceived),
            ("传输失败", false, () => _orb?.Present(OrbEvent.Failed)),
            ("验证码", false, () => _orb?.Present(OrbEvent.PreviewCode)),
        ], "orb-preview"));
    }
}
