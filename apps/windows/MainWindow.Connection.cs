using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalBridge.Windows.Connection;
using QRCoder;

namespace LocalBridge.Windows;

public partial class MainWindow
{
    private LanBridge? _connection;
    private Task? _connectionStartup;
    private bool _connectionFailed;
    private bool _windowClosed;
    private string? _qrUri;
    private BitmapImage? _qrImage;
    private bool _adding;
    private string? _invited;
    private Guid? _shownPrompt;
    private Guid? _answeredPrompt;
    private bool _awaitingPeer;
    private ContentControl? _nearbyQr;
    private StackPanel? _nearbyList;
    private ContentControl? _nearbyStatus;
    private DateTime _reconnectUntil;
    private string? _manualTarget;
    private string? _deviceDialogId;

    private Task StartConnectionAsync()
    {
        if (_connectionStartup is { IsCompleted: false }) return _connectionStartup;
        _connectionStartup = StartConnectionCoreAsync();
        return _connectionStartup;
    }

    private async Task StartConnectionCoreAsync()
    {
        if (_connection is not null || _windowClosed) return;
        _connectionFailed = false;
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LocalBridge", "Connection");
            var connection = await Task.Run(() => new LanBridge(path, "LocalBridge Device Identity v1", Environment.MachineName,
                receiveTarget: ConfiguredReceiveTarget, textReceived: OnTextReceived,
                companionPublisher: WindowsCompanionBeacon.Create()));
            if (_windowClosed)
            {
                connection.Texts.Received -= OnTextReceived;
                await connection.DisposeAsync();
                return;
            }
            _connection = connection;
            connection.Changed += OnConnectionChanged;
            connection.VerificationCodeReceived += OnVerificationCodeReceived;
            connection.Files.Changed += OnFileTransfersChanged;
            connection.Texts.Changed += OnTextTransfersChanged;
            RefreshConnection();
            RefreshFileTransfers();
            RefreshTextTransfers();
            if (_page == Page.Home && _qrUri is null) Render();
        }
        catch (Exception error) when (ConnectionError(error))
        {
            _connectionFailed = true;
            if (!_windowClosed) RefreshConnection();
        }
    }

    private async Task StopConnectionAsync()
    {
        if (_connection is not { } connection) return;
        _connection = null;
        connection.Changed -= OnConnectionChanged;
        connection.VerificationCodeReceived -= OnVerificationCodeReceived;
        connection.Files.Changed -= OnFileTransfersChanged;
        connection.Texts.Changed -= OnTextTransfersChanged;
        connection.Texts.Received -= OnTextReceived;
        await connection.DisposeAsync();
    }

    private static bool ConnectionError(Exception error) => error is IOException or UnauthorizedAccessException or
        InvalidDataException or SocketException or CryptographicException or JsonException;

    private void OnConnectionChanged() => Dispatcher.InvokeAsync(RefreshConnection, DispatcherPriority.Background);

    private void OnTextReceived(string text) => Dispatcher.InvokeAsync(() =>
    {
        if (!_windowClosed) _orb?.ShowReceivedText(text);
    }, DispatcherPriority.Background);

    private void SyncPairingAvailability() => _connection?.SetPairingOpen(IsVisible && (_adding || _shownPrompt is not null ||
        (_page == Page.Home && _devices.Length == 0 && DialogLayer.Visibility != Visibility.Visible)));

    private void RefreshConnection()
    {
        if (_windowClosed) return;
        RefreshVerificationCode();
        var state = _connection?.Snapshot;
        var devices = state?.Devices.Select(device => new Device(device.Name, device.Online, device.Id, device.TextReady)).ToArray() ?? [];
        var devicesChanged = !_devices.SequenceEqual(devices);
        var uri = _connection?.PairingUri;
        var qrChanged = _qrUri != uri;
        if (qrChanged)
        {
            _qrUri = uri;
            _qrImage = uri is null ? null : CreateQrImage(uri);
        }

        var newOnline = devices.FirstOrDefault(device => device.Online &&
            !_devices.Any(old => old.Key == device.Key && old.Online));
        var paired = devices.Any(device => !_devices.Any(old => old.Key == device.Key));
        _devices = devices;
        if (_deviceDialogId is { } edited && !devices.Any(device => device.Id == edited)) CloseDialog();
        _refreshCompanionPanel?.Invoke();
        var online = devices.Where(device => device.Online).ToArray();
        if (!online.Any(device => device.Key == _manualTarget)) _manualTarget = null;
        if (online.Length == 1) _selected = online[0].Key;
        else _selected = _manualTarget;
        if (newOnline is not null) _orb?.Present(OrbEvent.Connected, newOnline.Name);

        if (state?.Prompt is { } prompt && prompt.RequestId != _shownPrompt && prompt.RequestId != _answeredPrompt)
            ShowPairingConfirmation(prompt);
        else if (state?.Prompt is null && (_shownPrompt is not null || _awaitingPeer))
        {
            var committed = paired || _awaitingPeer && state?.Issue is null;
            _shownPrompt = null;
            _awaitingPeer = false;
            if (_adding && !committed) ShowNearbyDevices();
            else
            {
                _dialogDismissed = null;
                EndAdding();
                CloseDialog();
            }
        }

        SyncPairingAvailability();
        UpdateNearbyDevices();
        if (devicesChanged || qrChanged || _connectionFailed && _page == Page.Home) Render();
        RefreshExplorerTargets();
        if (devicesChanged) OfferFilePrompt();
    }

    private static BitmapImage CreateQrImage(string uri)
    {
        using var generator = new QRCodeGenerator();
        using var code = generator.CreateQrCode(uri, QRCodeGenerator.ECCLevel.M);
        using var renderer = new PngByteQRCode(code);
        using var png = new MemoryStream(renderer.GetGraphic(8));
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.StreamSource = png;
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private FrameworkElement LivePairingCode(double size)
    {
        if (_qrImage is null)
        {
            var notice = _connectionFailed ? "设备连接不可用" : _connection is null ? "正在启动连接" : "未连接局域网";
            var placeholder = Label(notice, 13, "Muted");
            placeholder.HorizontalAlignment = HorizontalAlignment.Center;
            placeholder.VerticalAlignment = VerticalAlignment.Center;
            var card = Card(placeholder, 14, "Surface", 14);
            card.Width = size;
            card.Height = Math.Min(size, 100);
            return card;
        }
        var image = new Image { Width = size, Height = size, Source = _qrImage };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.NearestNeighbor);
        AutomationProperties.SetName(image, "配对二维码");
        return new Border
        {
            Child = image, CornerRadius = new CornerRadius(14), Background = Brushes.White,
            Padding = new Thickness(6), HorizontalAlignment = HorizontalAlignment.Center
        };
    }

    private void ShowNearbyDevices()
    {
        _adding = true;
        _nearbyQr = new ContentControl { HorizontalAlignment = HorizontalAlignment.Center };
        _nearbyStatus = new ContentControl();
        _nearbyList = new StackPanel();
        var content = new StackPanel();
        content.Children.Add(_nearbyQr);
        AddText(content, "附近设备", 14, weight: FontWeights.SemiBold, top: 18);
        content.Children.Add(_nearbyStatus);
        content.Children.Add(new ScrollViewer
        {
            Content = _nearbyList, MaxHeight = 116, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        });
        ShowDialog("添加设备", content, EndAdding);
        SyncPairingAvailability();
        UpdateNearbyDevices();
    }

    private void UpdateNearbyDevices()
    {
        if (_nearbyQr is null || _nearbyStatus is null || _nearbyList is null) return;
        if (_nearbyQr.Tag as string != _qrUri || _nearbyQr.Content is null || _qrUri is null)
        {
            _nearbyQr.Tag = _qrUri;
            _nearbyQr.Content = LivePairingCode(180);
        }
        var state = _connection?.Snapshot;
        var nearby = state?.Nearby ?? [];
        _nearbyStatus.Content = _connectionFailed
            ? Button("重试", async () => await StartConnectionAsync(), "connection-retry")
            : _invited is not null ? Label($"等待 {_invited} 确认", 13, "Muted")
            : state?.Issue == "pairEnded" ? Label("配对已结束", 13, "Muted")
            : state?.Issue == "storage" ? Label("无法保存配对", 13, "Muted")
            : nearby.Length == 0 ? Label("暂无附近设备", 13, "Muted") : null;
        var previous = _nearbyList.Tag as NearbyDevice[];
        if (previous is not null && previous.SequenceEqual(nearby)) return;
        _nearbyList.Tag = nearby;
        _nearbyList.Children.Clear();
        foreach (var device in nearby)
        {
            var row = Button(device.Name, () =>
            {
                InviteNearby(device);
            }, "nearby-" + device.Id, Glyph.Phone);
            row.HorizontalContentAlignment = HorizontalAlignment.Left;
            row.Margin = new Thickness(0, 5, 0, 0);
            _nearbyList.Children.Add(row);
        }
    }

    private async void InviteNearby(NearbyDevice device)
    {
        if (_connection?.Invite(device.Id) != true) return;
        _invited = device.Name;
        UpdateNearbyDevices();
        await Task.Delay(20_000);
        if (_windowClosed || _invited != device.Name) return;
        _invited = null;
        UpdateNearbyDevices();
    }

    private void EndAdding()
    {
        _adding = false;
        _invited = null;
        _nearbyQr = null;
        _nearbyList = null;
        _nearbyStatus = null;
    }

    private void ShowPairingConfirmation(PairingPrompt prompt)
    {
        _shownPrompt = prompt.RequestId;
        _invited = null;
        _nearbyQr = null;
        _nearbyList = null;
        _nearbyStatus = null;
        var content = new StackPanel();
        var name = AddText(content, prompt.Name, 16, weight: FontWeights.SemiBold);
        name.TextAlignment = TextAlignment.Center;
        var code = AddText(content, string.Join(" ", prompt.Code.ToCharArray()), 34, "AccentInk", FontWeights.SemiBold, 10);
        code.FontFamily = new FontFamily("Consolas");
        code.TextAlignment = TextAlignment.Center;
        var tip = AddText(content, "与手机显示的数字一致时确认。", 13, "Muted", top: 10);
        tip.TextAlignment = TextAlignment.Center;
        var actions = DialogActions();
        actions.Children.Add(Button("拒绝", () => AnswerPrompt(prompt, false), "pair-reject"));
        var confirm = Button("数字一致", () => AnswerPrompt(prompt, true), "pair-confirm", background: "Action", foreground: "White");
        confirm.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(confirm);
        content.Children.Add(actions);
        ShowDialog("确认配对", content, () =>
        {
            _answeredPrompt = prompt.RequestId;
            _shownPrompt = null;
            _connection?.RespondToPairing(prompt.RequestId, false);
            EndAdding();
        });
    }

    private void AnswerPrompt(PairingPrompt prompt, bool allow)
    {
        _answeredPrompt = prompt.RequestId;
        _connection?.RespondToPairing(prompt.RequestId, allow);
        if (allow)
        {
            _awaitingPeer = true;
            ShowDialog("确认配对", Label("等待手机确认", 14, "Muted"), () =>
            {
                _awaitingPeer = false;
                _shownPrompt = null;
                EndAdding();
            });
            return;
        }
        _shownPrompt = null;
        _dialogDismissed = null;
        if (_adding) ShowNearbyDevices();
        else CloseDialog();
    }

    private void ShowDeviceSettings(string id)
    {
        if (_connection?.Snapshot.Devices.FirstOrDefault(device => device.Id == id) is not { } device) return;
        _deviceDialogId = id;
        var content = new StackPanel();
        var errorLabel = new ContentControl();
        var name = new TextBox
        {
            Text = device.Name, FontSize = 14, MaxLength = 40, Padding = new Thickness(9),
            MinWidth = 160, Margin = new Thickness(0, 0, 8, 0), VerticalContentAlignment = VerticalAlignment.Center
        };
        name.SetResourceReference(BackgroundProperty, "Control");
        name.SetResourceReference(ForegroundProperty, "Ink");
        name.SetResourceReference(BorderBrushProperty, "Edge");
        AutomationProperties.SetName(name, "设备名称");
        AutomationProperties.SetAutomationId(name, "device-name");
        var rename = Button("保存", () =>
        {
            if (SaveDeviceChange(() => _connection?.Rename(id, name.Text) == true)) errorLabel.Content = null;
            else errorLabel.Content = Label("无法保存名称", 13, "Muted");
        }, "device-rename");
        var nameRow = new DockPanel { Margin = new Thickness(0, 6, 0, 10) };
        DockPanel.SetDock(rename, Dock.Right);
        nameRow.Children.Add(rename);
        nameRow.Children.Add(name);
        AddText(content, "设备名称", 13, "Muted");
        content.Children.Add(nameRow);

        void Permission(string title, string key, bool value, Func<DevicePermissions, bool, DevicePermissions> change)
        {
            var toggle = new ToggleButton
            {
                Content = Label(title, 14), Style = (Style)FindResource("OrbSwitch"), IsChecked = value,
                Margin = new Thickness(0, 2, 0, 2),
            };
            AutomationProperties.SetName(toggle, title);
            AutomationProperties.SetAutomationId(toggle, "permission-" + key);
            toggle.Click += (_, _) =>
            {
                var desired = toggle.IsChecked == true;
                var current = _connection?.Snapshot.Devices.FirstOrDefault(peer => peer.Id == id);
                if (current is not null && SaveDeviceChange(() => _connection!.SetPermissions(id, change(current.Permissions, desired))))
                    errorLabel.Content = null;
                else
                {
                    toggle.IsChecked = !desired;
                    errorLabel.Content = Label("无法保存权限", 13, "Muted");
                }
            };
            content.Children.Add(toggle);
        }

        Permission("文件与照片", "files", device.Permissions.Files, (value, enabled) => value with { Files = enabled });
        Permission("自动接收", "auto-receive", device.Permissions.AutoReceive, (value, enabled) => value with { AutoReceive = enabled });
        Permission("文本与链接", "text", device.Permissions.Text, (value, enabled) => value with { Text = enabled });
        Permission("验证码快捷复制", "codes", device.Permissions.Codes, (value, enabled) => value with { Codes = enabled });
        var companionPanel = new ContentControl();
        content.Children.Add(companionPanel);
        content.Children.Add(errorLabel);
        var actions = DialogActions();
        actions.Children.Add(Button("解除配对", () => ShowUnpairConfirmation(id), "device-unpair"));
        content.Children.Add(actions);
        ShowDialog("设备设置", new ScrollViewer
        {
            Content = content, MaxHeight = 390, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        }, () => _deviceDialogId = null);
        AttachCompanionPanel(companionPanel, id, _connection);
    }

    private static bool SaveDeviceChange(Func<bool> change)
    {
        try { return change(); }
        catch (Exception error) when (ConnectionError(error)) { return false; }
    }

    private void ShowUnpairConfirmation(string id)
    {
        if (_connection?.Snapshot.Devices.FirstOrDefault(device => device.Id == id) is not { } device) return;
        var content = new StackPanel();
        AddText(content, $"解除与 {device.Name} 的配对？", 15);
        var actions = DialogActions();
        actions.Children.Add(Button("取消", () => ShowDeviceSettings(id), "unpair-cancel"));
        var confirm = Button("解除配对", async () =>
        {
            try
            {
                if (_connection is { } connection) await connection.UnpairAsync(id);
                if (_deviceDialogId == id) CloseDialog();
            }
            catch (Exception error) when (ConnectionError(error)) { ShowMessage("解除配对", "无法保存设备变更。"); }
        }, "unpair-confirm", background: "Action", foreground: "White");
        confirm.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(confirm);
        content.Children.Add(actions);
        ShowDialog("解除配对", content, () => _deviceDialogId = null);
    }

    private static StackPanel DialogActions() => new()
    {
        Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0)
    };

    private async void ReconnectDevices()
    {
        if (_connection is null) await StartConnectionAsync();
        _connection?.Reconnect();
        _reconnectUntil = DateTime.Now.AddSeconds(3);
        Render();
        await Task.Delay(3_000);
        if (!_windowClosed && _page == Page.Home && DateTime.Now >= _reconnectUntil) Render();
    }
}
