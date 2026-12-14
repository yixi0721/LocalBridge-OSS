using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace LocalBridge.Windows;

public partial class MainWindow : Window
{
    private enum Page { Home, Transfers, Devices, Settings }
    private enum Scenario { Unpaired, Offline, Single, Multiple, Transferring }
    private sealed record Device(string Name, bool Online, string? Id = null, bool TextReady = false)
    {
        public string Key => Id ?? Name;
    }
    private sealed record Transfer(string Name, string Detail, bool Done);

    private static readonly (Page Page, string Label, Glyph Glyph)[] Navigation =
    [
        (Page.Home, "首页", Glyph.Home), (Page.Transfers, "传输", Glyph.Transfer),
        (Page.Devices, "设备", Glyph.Devices), (Page.Settings, "设置", Glyph.Settings)
    ];
    private static readonly (Scenario State, string Label)[] Scenarios =
    [
        (Scenario.Unpaired, "未配对"), (Scenario.Offline, "全部离线"), (Scenario.Single, "单台在线"),
        (Scenario.Multiple, "多台在线"), (Scenario.Transferring, "传输中")
    ];
    private static readonly (AppearanceMode Mode, string Label)[] Themes =
    [
        (AppearanceMode.System, "跟随系统"), (AppearanceMode.Light, "浅色"), (AppearanceMode.Dark, "深色")
    ];

    private readonly bool _preview = Environment.GetCommandLineArgs().Contains("--preview");
    private BridgePreferences _preferences = BridgePreferences.Load();
    private Page _page;
    private Scenario _scenario;
    private Device[] _devices = [];
    private string? _selected;
    private Transfer? _transfer;
    private IInputElement? _dialogFocus;
    private Action? _dialogDismissed;
    private readonly Action<string> _openTransferTarget;
    private readonly Action<string> _copyTransferText;
    private Task? _stoppingClient;

    internal ImageSource BrandMark => (ImageSource)Resources["BrandMark"];

    public MainWindow() : this(target => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true }), null) { }

    internal MainWindow(Action<string> openTransferTarget, Action<string>? copyTransferText)
    {
        _openTransferTarget = openTransferTarget;
        _copyTransferText = copyTransferText ?? (text => WindowsTextClipboard.Write(new WindowInteropHelper(this).Handle, text));
        InitializeComponent();
        BridgeTheme.Apply(this, _preferences.Theme, animate: false);
        SourceInitialized += (_, _) =>
        {
            BridgeTheme.Apply(this, _preferences.Theme, animate: false);
            if (!_preview) InitializeVerificationCodes();
        };
        if (!_preview) InitializeFileInput();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible) CancelPendingCompanion();
            SyncPairingAvailability();
        };
        SystemEvents.UserPreferenceChanged += OnSystemPreferenceChanged;
        Loaded += async (_, _) =>
        {
            SyncOrb();
            if (!_preview) await StartConnectionAsync();
        };
        Closed += (_, _) => _ = StopClientAsync();
        Render();
    }

    internal Task StopClientAsync() => _stoppingClient ??= StopClientCoreAsync();

    private async Task StopClientCoreAsync()
    {
        _windowClosed = true;
        EndCompanionPanel();
        CloseVerificationCodes();
        SystemEvents.UserPreferenceChanged -= OnSystemPreferenceChanged;
        _orb?.Close();
        _orb = null;
        if (_connectionStartup is { } startup) await startup;
        await StopConnectionAsync();
    }

    private void OnSystemPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_windowClosed) return;
            if (_preferences.Theme == AppearanceMode.System)
            {
                BridgeTheme.Apply(this, AppearanceMode.System, animate: true);
                SyncOrb();
                Render();
            }
            else _orb?.RefreshSystemEffects();
        });
    }

    private void Render()
    {
        var focused = Keyboard.FocusedElement as DependencyObject;
        var focusedId = focused is null ? null : AutomationProperties.GetAutomationId(focused);
        var scroll = PageScroll.VerticalOffset;
        NavTop.Children.Clear();
        NavBottom.Children.Clear();
        PageActions.Children.Clear();
        Body.Children.Clear();
        _fileRows = _historyRows = null;
        _historyEmpty = null;
        _clearHistory = null;
        PageTitle.Text = Navigation.First(item => item.Page == _page).Label;
        foreach (var item in Navigation)
        {
            var page = item.Page;
            var selected = _page == page;
            var button = Button(item.Label, () => Navigate(page), $"nav-{page}",
                item.Glyph, selected ? "Tint" : "Transparent", selected ? "AccentInk" : "Muted");
            button.HorizontalContentAlignment = HorizontalAlignment.Left;
            button.Height = 46;
            button.Margin = new Thickness(0, 0, 0, 5);
            AutomationProperties.SetItemStatus(button, selected ? "当前页面" : "");
            (page == Page.Settings ? NavBottom : NavTop).Children.Add(button);
        }

        switch (_page)
        {
            case Page.Home: RenderHome(); break;
            case Page.Transfers: RenderTransfers(); break;
            case Page.Devices: RenderDevices(); break;
            case Page.Settings: RenderSettings(); break;
        }

        if (!string.IsNullOrEmpty(focusedId))
        {
            var replacement = Descendants(Shell).OfType<System.Windows.Controls.Primitives.ButtonBase>()
                .FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == focusedId);
            replacement?.Focus();
        }
        PageScroll.ScrollToVerticalOffset(scroll);
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            yield return child;
            foreach (var descendant in Descendants(child))
                yield return descendant;
        }
    }

    private void Navigate(Page page)
    {
        if (page == _page) return;
        _page = page;
        SyncPairingAvailability();
        Render();
        PageScroll.ScrollToTop();
        if (SystemParameters.ClientAreaAnimation)
        {
            var shift = new TranslateTransform();
            Body.RenderTransform = shift;
            Body.BeginAnimation(OpacityProperty, new DoubleAnimation(0.52, 1, TimeSpan.FromMilliseconds(175)));
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(5, 0, TimeSpan.FromMilliseconds(175)));
        }
    }

    private void RenderHome()
    {
        if (_devices.Length == 0)
        {
            var hero = new Grid { Margin = new Thickness(28, 30, 38, 30) };
            hero.ColumnDefinitions.Add(new ColumnDefinition());
            hero.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var content = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            content.Children.Add(IconTile(Glyph.Phone, 44, 12));
            AddText(content, "连接手机", 28, weight: FontWeights.SemiBold, top: 13);
            AddText(content, "用手机上的 LocalBridge 扫码", 14, "Muted", top: 6);
            var add = Button("添加设备", ShowPairing, "home-add", Glyph.Add, "Action", "White");
            add.HorizontalAlignment = HorizontalAlignment.Left;
            add.Margin = new Thickness(0, 18, 0, 0);
            content.Children.Add(add);
            hero.Children.Add(content);
            var qr = PairingCode(_preview ? 130 : 168);
            qr.Margin = new Thickness(20, 0, 0, 0);
            qr.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(qr, 1);
            hero.Children.Add(qr);
            var backdrop = new Grid();
            var rings = new Canvas
            {
                Width = 0, Height = 0, HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 113, 23),
                IsHitTestVisible = false,
            };
            foreach (var (radius, opacity) in new[] { (119, 0.19), (161, 0.13), (206, 0.09), (254, 0.055) })
            {
                var ring = new System.Windows.Shapes.Ellipse
                {
                    Width = radius * 2, Height = radius * 2, StrokeThickness = 1, Opacity = opacity,
                };
                ring.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "Accent");
                Canvas.SetLeft(ring, -radius);
                Canvas.SetTop(ring, -radius);
                rings.Children.Add(ring);
            }
            backdrop.Children.Add(rings);
            backdrop.Children.Add(hero);
            backdrop.SizeChanged += (_, args) =>
                backdrop.Clip = new RectangleGeometry(new Rect(args.NewSize), 21, 21);
            var card = Card(backdrop, 0, "Hero", 22);
            var gradient = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
            var start = new GradientStop { Offset = 0.12 };
            var end = new GradientStop { Offset = 1 };
            gradient.GradientStops.Add(start);
            gradient.GradientStops.Add(end);
            BindGradient(start, "Hero");
            BindGradient(end, "HeroEnd");
            card.Background = gradient;
            Body.Children.Add(card);
        }
        else
        {
            PageActions.Children.Add(Button("添加设备", ShowPairing, "home-add", Glyph.Add));
            var title = _devices.All(device => !device.Online) ? "设备离线" : "发送到";
            Section(title);
            RenderDeviceList(selectable: true);
            if (_devices.All(device => !device.Online))
            {
                var retrying = !_preview && DateTime.Now < _reconnectUntil;
                var reconnect = Button(retrying ? "正在重连…" : "重新连接", ShowOffline, "reconnect", Glyph.Transfer);
                reconnect.IsEnabled = !retrying;
                reconnect.HorizontalAlignment = HorizontalAlignment.Left;
                reconnect.Margin = new Thickness(0, 11, 0, 0);
                Body.Children.Add(reconnect);
            }
        }

        Section("快捷发送", 25);
        var shortcuts = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3 };
        var actions = new[] { ("发送文件", Glyph.File), ("发送文件夹", Glyph.Folder), ("发送文本", Glyph.Text) };
        foreach (var (label, icon) in actions)
        {
            var button = ActionCard(label, icon, () => ShowSend(label));
            button.IsEnabled = _selected is not null && (_preview || icon != Glyph.Text || CanSendText(_selected));
            if (icon != Glyph.Text) button.Margin = new Thickness(0, 0, 10, 0);
            shortcuts.Children.Add(button);
        }
        Body.Children.Add(shortcuts);

        if (!_preview) AddFileRows();
        else if (_transfer is not null)
        {
            Section(_transfer.Done ? "最近传输" : "正在传输", 25);
            Body.Children.Add(TransferCard(_transfer));
        }
    }

    private void BindGradient(GradientStop stop, string brushKey)
    {
        System.Windows.Data.BindingOperations.SetBinding(stop, GradientStop.ColorProperty,
            new System.Windows.Data.Binding(nameof(SolidColorBrush.Color)) { Source = Resources[brushKey] });
    }

    private void RenderTransfers()
    {
        var photo = Button("打开照片目录", () => OpenReceiveFolder(photos: true), "open-photo-folder", Glyph.Photo);
        var file = Button("打开文件目录", () => OpenReceiveFolder(photos: false), "open-file-folder", Glyph.Folder);
        photo.Margin = new Thickness(0, 0, 8, 0);
        PageActions.Children.Add(photo);
        PageActions.Children.Add(file);
        if (!_preview)
        {
            AddTransferHistory();
            return;
        }
        if (_transfer is null)
        {
            Body.Children.Add(EmptyCard(Glyph.Transfer, "暂无传输记录"));
            return;
        }
        Section(_transfer.Done ? "传输记录" : "正在传输");
        Body.Children.Add(TransferCard(_transfer));
    }

    private void RenderDevices()
    {
        PageActions.Children.Add(Button("添加设备", ShowPairing, "devices-add", Glyph.Add, "Action", "White"));
        if (_devices.Length == 0)
            Body.Children.Add(EmptyCard(Glyph.Devices, "暂无已配对设备"));
        else
            RenderDeviceList(selectable: false);
    }

    private void RenderDeviceList(bool selectable)
    {
        for (var index = 0; index < _devices.Length; index++)
        {
            var device = _devices[index];
            var selected = device.Key == _selected;
            var row = new DockPanel();
            var status = Label(device.Online ? "在线" : "离线", 13, device.Online ? "Online" : "Muted");
            if (device.Online && SystemParameters.ClientAreaAnimation)
                status.BeginAnimation(OpacityProperty, new DoubleAnimation(0.45, 1, TimeSpan.FromMilliseconds(210)));
            status.VerticalAlignment = VerticalAlignment.Center;
            status.Margin = new Thickness(12, 0, 0, 0);
            DockPanel.SetDock(status, Dock.Right);
            row.Children.Add(status);
            if (selected && selectable)
            {
                var check = BridgeIcon.Draw(Glyph.Check, "AccentInk", 18);
                DockPanel.SetDock(check, Dock.Right);
                check.Margin = new Thickness(10, 0, 0, 0);
                row.Children.Add(check);
            }
            var icon = IconTile(Glyph.Phone);
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            var name = Label(device.Name, 15, weight: FontWeights.SemiBold);
            name.VerticalAlignment = VerticalAlignment.Center;
            name.Margin = new Thickness(12, 0, 0, 0);
            row.Children.Add(name);
            if (selectable && !device.Online)
            {
                var offline = Card(row, 14);
                offline.Margin = new Thickness(0, 0, 0, 6);
                Body.Children.Add(offline);
                continue;
            }
            var button = Button(device.Name, () =>
            {
                if (!selectable)
                {
                    if (_preview) ShowMessage(device.Name, device.Online ? "在线 · 演示设备" : "离线 · 演示设备");
                    else ShowDeviceSettings(device.Key);
                    return;
                }
                if (!_preview) _manualTarget = device.Key;
                _selected = device.Key;
                Render();
            }, $"device-{index}", background: selectable && selected ? "Tint" : "Surface");
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(14, 10, 14, 10);
            button.Content = row;
            button.Margin = new Thickness(0, 0, 0, 6);
            AutomationProperties.SetItemStatus(button, selected && selectable ? "已选中" : device.Online ? "在线" : "离线");
            Body.Children.Add(button);
        }
    }

    private void RenderSettings()
    {
        Section("外观");
        var current = Themes.Select(item => (item.Label, item.Mode == _preferences.Theme,
            (Action)(() => SavePreferences(_preferences with { Theme = item.Mode })))).ToArray();
        Body.Children.Add(ChoiceCard(current, "theme"));
        Section("接收目录", 24);
        var rows = new StackPanel();
        rows.Children.Add(FolderSetting("照片目录", true));
        rows.Children.Add(FolderSetting("文件目录", false));
        Body.Children.Add(Card(rows, 4));
        if (_preview)
        {
            Section("首页演示", 24);
            var scenarios = Scenarios.Select(item => (item.Label, item.State == _scenario,
                (Action)(() => ApplyScenario(item.State)))).ToArray();
            Body.Children.Add(ChoiceCard(scenarios, "scenario"));
        }
        RenderOrbSettings();
        if (!_preview)
        {
            RenderWindowSettings();
            RenderVerificationCodeSettings();
        }
    }

    private FrameworkElement ChoiceCard((string Label, bool Selected, Action Apply)[] options, string id)
    {
        var row = new WrapPanel();
        for (var index = 0; index < options.Length; index++)
        {
            var option = options[index];
            var button = Button(option.Label, option.Apply, $"{id}-{index}",
                option.Selected ? Glyph.Check : null,
                option.Selected ? "Tint" : "Control", option.Selected ? "AccentInk" : "Ink");
            button.Margin = new Thickness(0, 0, 8, 4);
            AutomationProperties.SetItemStatus(button, option.Selected ? "已选中" : "");
            row.Children.Add(button);
        }
        return Card(row, 14);
    }

    private FrameworkElement FolderSetting(string label, bool photos)
    {
        var row = new DockPanel { Margin = new Thickness(12, 9, 12, 9) };
        var change = Button("更改", () => ChangeFolder(photos), photos ? "change-photo-folder" : "change-file-folder");
        AutomationProperties.SetName(change, $"更改{label}");
        DockPanel.SetDock(change, Dock.Right);
        row.Children.Add(change);
        var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        AddText(details, label, 14, weight: FontWeights.SemiBold);
        string path;
        try { path = _preferences.ReceiveFolder(photos); }
        catch (IOException) { path = "系统目录不可用"; }
        var directory = AddText(details, path, 12, "Muted", top: 4);
        directory.TextTrimming = TextTrimming.CharacterEllipsis;
        directory.TextWrapping = TextWrapping.NoWrap;
        directory.ToolTip = path;
        row.Children.Add(details);
        return row;
    }

    private void ApplyScenario(Scenario scenario)
    {
        _scenario = scenario;
        _devices = scenario switch
        {
            Scenario.Unpaired => [],
            Scenario.Offline => [new("演示手机", false), new("演示平板", false)],
            Scenario.Multiple => [new("演示手机", true), new("演示平板", true)],
            _ => [new("演示手机", true)],
        };
        var online = _devices.Where(device => device.Online).ToArray();
        _selected = online.Length == 1 ? online[0].Name : null;
        _transfer = scenario == Scenario.Transferring ? new("示例文档.pdf", "演示手机 · 正在发送", false) : null;
        if (_page == Page.Home) Render();
        else Navigate(Page.Home);
        if (scenario == Scenario.Transferring) _orb?.Present(OrbEvent.Progress);
        else if (online.Length > 0) _orb?.Present(OrbEvent.Connected, online[0].Name);
        else _orb?.Present(OrbEvent.Idle);
    }

    private FrameworkElement TransferCard(Transfer transfer)
    {
        var row = new DockPanel();
        var mark = IconTile(transfer.Done ? Glyph.Check : Glyph.File);
        DockPanel.SetDock(mark, Dock.Left);
        row.Children.Add(mark);
        var status = Label(transfer.Done ? "已完成" : "64%", 14, "AccentInk", FontWeights.SemiBold);
        status.Margin = new Thickness(16, 0, 0, 0);
        status.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(status, Dock.Right);
        row.Children.Add(status);
        var details = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        AddText(details, transfer.Name, 15, weight: FontWeights.SemiBold);
        AddText(details, transfer.Detail, 13, "Muted", top: 3);
        if (!transfer.Done)
        {
            var progress = new ProgressBar
            {
                Height = 5, Value = 64, Margin = new Thickness(0, 9, 0, 0), BorderThickness = new Thickness(0),
            };
            if (SystemParameters.ClientAreaAnimation)
                progress.BeginAnimation(ProgressBar.ValueProperty, new DoubleAnimation(0, 64, TimeSpan.FromMilliseconds(260)));
            progress.SetResourceReference(ForegroundProperty, "Accent");
            progress.SetResourceReference(BackgroundProperty, "Control");
            AutomationProperties.SetName(progress, "传输进度");
            details.Children.Add(progress);
        }
        row.Children.Add(details);
        return Card(row, 15);
    }

    private void ShowPairing()
    {
        if (!_preview)
        {
            ShowNearbyDevices();
            return;
        }
        var content = new StackPanel();
        AddText(content, "在手机上打开 LocalBridge，扫描二维码。", 14, "Muted");
        var code = PairingCode(208);
        code.Margin = new Thickness(0, 18, 0, 6);
        content.Children.Add(code);
        ShowDialog("添加设备", content);
    }

    private void ShowOffline()
    {
        if (_preview) ShowMessage("重新连接", "设备仍处于离线状态。");
        else ReconnectDevices();
    }

    private void ShowSend(string label)
    {
        if (_selected is not { } target) return;
        if (!_preview)
        {
            if (label == "发送文本") ShowTextComposer(target);
            else PickSendPaths(target, folders: label == "发送文件夹");
            return;
        }
        var content = new StackPanel();
        AddText(content, $"发送到 {target}", 15);
        var send = Button("演示发送", () =>
        {
            _transfer = new(label == "发送文本" ? "示例文本" : label == "发送文件夹" ? "示例文件夹" : "示例文档.pdf",
                $"{target} · 发送", true);
            CloseDialog();
            _orb?.Present(OrbEvent.Sent);
            Render();
        }, "preview-send", background: "Action", foreground: "White");
        send.Margin = new Thickness(0, 17, 0, 0);
        send.HorizontalAlignment = HorizontalAlignment.Right;
        content.Children.Add(send);
        ShowDialog(label, content);
    }

    private void ChangeFolder(bool photos)
    {
        _filePickerOpen = true;
        try
        {
            var current = _preferences.ReceiveFolder(photos);
            var picker = new OpenFolderDialog
            {
                Title = photos ? "选择照片目录" : "选择文件目录",
                InitialDirectory = Directory.Exists(current) ? current : Path.GetDirectoryName(current),
            };
            if (picker.ShowDialog(this) == true)
                SavePreferences(photos
                    ? _preferences with { PhotoFolder = picker.FolderName }
                    : _preferences with { FileFolder = picker.FolderName });
        }
        catch (IOException)
        {
            ShowMessage("无法打开目录", "请检查系统接收目录。");
        }
        finally { _filePickerOpen = false; OfferFilePrompt(); }
    }

    private bool SavePreferences(BridgePreferences next)
    {
        try
        {
            next.Save();
            var themeChanged = next.Theme != _preferences.Theme;
            var orbChanged = next.Orb != _preferences.Orb;
            _preferences = next;
            if (themeChanged) BridgeTheme.Apply(this, next.Theme, animate: true);
            if (themeChanged || orbChanged) SyncOrb();
            RefreshVerificationCode();
            Render();
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowMessage("无法保存设置", "请检查 LocalBridge 的本地设置目录。");
            return false;
        }
    }

    private void OpenReceiveFolder(bool photos)
    {
        try
        {
            var folder = _preferences.ReceiveFolder(photos);
            if (_preferences.ConfiguredFolder(photos) is null)
                Directory.CreateDirectory(folder);
            if (!Directory.Exists(folder))
                throw new DirectoryNotFoundException();
            _openTransferTarget(folder);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            ShowMessage(photos ? "无法打开照片目录" : "无法打开文件目录", "请在设置中检查接收目录。");
        }
    }

    private void ShowMessage(string title, string message) => ShowDialog(title, Label(message, 14, "Muted"));

    private void ShowDialog(string title, FrameworkElement content, Action? dismissed = null)
    {
        EndCompanionPanel();
        if (DialogLayer.Visibility != Visibility.Visible) _dialogFocus = Keyboard.FocusedElement;
        if (!ReferenceEquals(content, _explorerView)) _explorerView = _explorerButtons = null;
        _dialogDismissed = dismissed;
        DialogLayer.Children.Clear();
        var close = Button("关闭", CloseDialog, "dialog-close", Glyph.Close);
        var card = DialogCard(title, content, close);
        DialogLayer.Children.Add(card);
        DialogLayer.Visibility = Visibility.Visible;
        UpdateDialogBackdrop();
        if (VerificationCodeLayer.Visibility != Visibility.Visible && ClosePromptLayer.Visibility != Visibility.Visible) close.Focus();
        AnimateDialog(card);
    }

    private Border DialogCard(string title, FrameworkElement content, Button close)
    {
        var layout = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        DockPanel.SetDock(close, Dock.Right);
        header.Children.Add(close);
        var heading = Label(title, 22, weight: FontWeights.SemiBold);
        heading.VerticalAlignment = VerticalAlignment.Center;
        header.Children.Add(heading);
        layout.Children.Add(header);
        layout.Children.Add(content);
        var card = Card(layout, 22);
        card.Width = 390;
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        return card;
    }

    private static void AnimateDialog(Border card)
    {
        if (SystemParameters.ClientAreaAnimation)
        {
            var scale = new ScaleTransform(1, 1);
            card.RenderTransformOrigin = new Point(0.5, 0.5);
            card.RenderTransform = scale;
            var animation = new DoubleAnimation(0.97, 1, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut },
            };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        }
    }

    private void UpdateDialogBackdrop()
    {
        var closing = ClosePromptLayer.Visibility == Visibility.Visible;
        var viewingCode = VerificationCodeLayer.Visibility == Visibility.Visible;
        var overlay = closing || viewingCode || DialogLayer.Visibility == Visibility.Visible;
        DialogLayer.IsEnabled = !closing && !viewingCode;
        DialogLayer.Opacity = closing || viewingCode ? 0 : 1;
        ClosePromptLayer.IsEnabled = !viewingCode;
        ClosePromptLayer.Opacity = viewingCode ? 0 : 1;
        Shell.IsEnabled = !overlay;
        Shell.Effect = overlay ? new BlurEffect { Radius = 8 } : null;
    }

    private void CloseDialog()
    {
        EndCompanionPanel();
        DialogLayer.Visibility = Visibility.Collapsed;
        DialogLayer.Children.Clear();
        UpdateDialogBackdrop();
        _dialogFocus?.Focus();
        _dialogFocus = null;
        var dismissed = _dialogDismissed;
        _dialogDismissed = null;
        dismissed?.Invoke();
        SyncPairingAvailability();
        if (!_preview) Dispatcher.InvokeAsync(OfferFilePrompt);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape && VerificationCodeLayer.Visibility == Visibility.Visible)
        {
            DismissVerificationCode();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && ClosePromptLayer.Visibility == Visibility.Visible)
        {
            CloseWindowPrompt();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && DialogLayer.Visibility == Visibility.Visible)
        {
            CloseDialog();
            e.Handled = true;
        }
        else if (!_preview && e.Key == Key.V && Keyboard.Modifiers == ModifierKeys.Control &&
            DialogLayer.Visibility != Visibility.Visible && ClosePromptLayer.Visibility != Visibility.Visible &&
            VerificationCodeLayer.Visibility != Visibility.Visible && TryPasteFiles()) e.Handled = true;
        base.OnPreviewKeyDown(e);
    }

    private Button ActionCard(string label, Glyph icon, Action action)
    {
        var layout = new DockPanel();
        var arrow = BridgeIcon.Draw(Glyph.Arrow, "Muted", 15);
        DockPanel.SetDock(arrow, Dock.Right);
        layout.Children.Add(arrow);
        var column = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        column.Children.Add(IconTile(icon, 38, 10));
        AddText(column, label, 15, weight: FontWeights.SemiBold, top: 10);
        layout.Children.Add(column);
        var button = Button(label, action, $"send-{icon}", background: "Surface");
        button.Content = layout;
        button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        button.Padding = new Thickness(16, 0, 14, 0);
        button.Height = 103;
        return button;
    }

    private FrameworkElement EmptyCard(Glyph icon, string title)
    {
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var tile = IconTile(icon, 48, 13);
        tile.HorizontalAlignment = HorizontalAlignment.Center;
        stack.Children.Add(tile);
        var label = AddText(stack, title, 16, "Muted", FontWeights.SemiBold, 13);
        label.TextAlignment = TextAlignment.Center;
        return Card(stack, 55, radius: 20);
    }

    private FrameworkElement PairingCode(double size = 130)
    {
        if (!_preview) return LivePairingCode(size);
        var image = new Image
        {
            Width = size, Height = size,
            Source = new BitmapImage(new Uri("pack://application:,,,/Resources/pairing-preview.png")),
        };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        AutomationProperties.SetName(image, "演示二维码");
        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
        var tile = new Border
        {
            Child = image, CornerRadius = new CornerRadius(14), Background = Brushes.White,
            Padding = new Thickness(10), HorizontalAlignment = HorizontalAlignment.Center,
            Effect = new DropShadowEffect
            {
                Color = Color.FromRgb(20, 65, 130), Opacity = 0.15, BlurRadius = 22, ShadowDepth = 5, Direction = 270,
            },
        };
        stack.Children.Add(tile);
        var caption = AddText(stack, "演示二维码", 12, "Muted", top: 8);
        caption.TextAlignment = TextAlignment.Center;
        return stack;
    }

    private TextBlock Section(string title, double top = 0)
    {
        var heading = AddText(Body, title, 18, weight: FontWeights.SemiBold, top: top);
        heading.Margin = new Thickness(0, top, 0, 10);
        AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
        return heading;
    }

    private Border Card(UIElement child, double padding, string background = "Surface", double radius = 17)
    {
        var card = new Border
        {
            Child = child, CornerRadius = new CornerRadius(radius), Padding = new Thickness(padding),
            BorderThickness = new Thickness(1),
        };
        card.SetResourceReference(Border.BorderBrushProperty, "Edge");
        card.SetResourceReference(Border.BackgroundProperty, background);
        return card;
    }

    private static Border IconTile(Glyph icon, double size = 38, double radius = 10)
    {
        var tile = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(radius),
            HorizontalAlignment = HorizontalAlignment.Left, Child = BridgeIcon.Draw(icon, "AccentInk", size * 0.55),
        };
        tile.SetResourceReference(Border.BackgroundProperty, "Tint");
        return tile;
    }

    private Button Button(string label, Action invoke, string id, Glyph? icon = null,
        string background = "Control", string foreground = "Ink")
    {
        var button = new Button { Style = (Style)FindResource("BridgeButton") };
        if (background == "Transparent") button.Background = Brushes.Transparent;
        else button.SetResourceReference(BackgroundProperty, background);
        if (foreground == "White") button.Foreground = Brushes.White;
        else button.SetResourceReference(ForegroundProperty, foreground);
        var text = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center };
        text.SetBinding(TextBlock.ForegroundProperty, new System.Windows.Data.Binding(nameof(Foreground)) { Source = button });
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon is { } glyph)
        {
            var symbol = BridgeIcon.Draw(glyph, foreground, 18);
            symbol.Margin = new Thickness(0, 0, 8, 0);
            content.Children.Add(symbol);
        }
        content.Children.Add(text);
        button.Content = content;
        AutomationProperties.SetName(button, label);
        AutomationProperties.SetAutomationId(button, id);
        button.Click += (_, _) => invoke();
        return button;
    }

    private static TextBlock Label(string text, double size, string color = "Ink", FontWeight? weight = null)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, color);
        return label;
    }

    private static TextBlock AddText(Panel layout, string text, double size, string color = "Ink",
        FontWeight? weight = null, double top = 0)
    {
        var label = Label(text, size, color, weight);
        label.Margin = new Thickness(0, top, 0, 0);
        layout.Children.Add(label);
        return label;
    }
}
