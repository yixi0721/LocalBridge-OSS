using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using LocalBridge.Windows.Connection;

namespace LocalBridge.Windows;

public partial class MainWindow
{
    private Action? _refreshCompanionPanel;
    private Action? _endCompanionPanel;

    private void CancelPendingCompanion()
    {
        if (_deviceDialogId is { } id && _connection?.GetCompanionStatus(id).ExpiresAt != null)
            _connection.CancelCompanionOffer(id);
    }

    private void EndCompanionPanel()
    {
        _endCompanionPanel?.Invoke();
        _endCompanionPanel = _refreshCompanionPanel = null;
    }

    private void AttachCompanionPanel(ContentControl host, string id, LanBridge connection)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        var update = CreateCompanionPanel(host,
            async () => await connection.BeginCompanionOfferAsync(id),
            () => connection.CancelCompanionOffer(id));
        void Refresh()
        {
            var device = connection.Snapshot.Devices.FirstOrDefault(item => item.Id == id);
            if (device == null) return;
            var status = connection.GetCompanionStatus(id);
            update(device, status);
            timer.IsEnabled = status.ExpiresAt.HasValue;
        }
        timer.Tick += (_, _) => Refresh();
        _refreshCompanionPanel = Refresh;
        _endCompanionPanel = () =>
        {
            timer.Stop();
            connection.CancelCompanionOffer(id);
        };
        Refresh();
    }

    private Action<ConnectedDevice, CompanionOfferStatus> CreateCompanionPanel(ContentControl host, Action start, Action cancel)
    {
        var panel = new DockPanel { MinHeight = 40, Margin = new Thickness(0, 6, 0, 2) };
        var begin = Button("开始蓝牙核验", start, "companion-begin", background: "Tint", foreground: "AccentInk");
        var retry = Button("重试", start, "companion-retry", background: "Tint", foreground: "AccentInk");
        var stop = Button("取消核验", cancel, "companion-cancel");
        var message = Label("", 13, "Muted");
        message.VerticalAlignment = VerticalAlignment.Center;
        message.Margin = new Thickness(0, 0, 8, 0);
        DockPanel.SetDock(begin, Dock.Right);
        DockPanel.SetDock(retry, Dock.Right);
        DockPanel.SetDock(stop, Dock.Right);
        panel.Children.Add(begin);
        panel.Children.Add(retry);
        panel.Children.Add(stop);
        panel.Children.Add(message);
        host.Content = panel;
        return (device, status) =>
        {
            var disconnected = status.Phase == CompanionOfferPhase.Unavailable &&
                status.Failure == CompanionFailureReason.PhoneDisconnected;
            host.Visibility = device.Permissions.Codes && (disconnected || device.Online && status.Supported)
                ? Visibility.Visible : Visibility.Collapsed;
            if (host.Visibility != Visibility.Visible) return;
            var pending = status.ExpiresAt.HasValue;
            var seconds = status.ExpiresAt is { } expiry
                ? Math.Clamp((int)Math.Ceiling((expiry - DateTimeOffset.UtcNow).TotalSeconds), 0, CompanionWire.LifetimeSeconds)
                : 0;
            message.Text = !status.Selected && !disconnected ? "请在手机上将本机设为验证码接收电脑"
                : status.Phase switch
                {
                    CompanionOfferPhase.Starting => $"正在启动核验 · {seconds} 秒",
                    CompanionOfferPhase.Waiting => $"等待手机确认 · {seconds} 秒",
                    CompanionOfferPhase.Verified => "电脑已核验，请在手机确认关联状态",
                    CompanionOfferPhase.Canceled => "已取消核验",
                    CompanionOfferPhase.Expired => "核验已超时",
                    CompanionOfferPhase.Unavailable => CompanionFailureMessage(status.Failure),
                    _ => status.CanStart ? $"限时 {CompanionWire.LifetimeSeconds} 秒" : "等待连接就绪",
                };
            var canStart = !pending && !disconnected && status.CanStart && status.Phase != CompanionOfferPhase.Verified;
            var failed = status.Phase == CompanionOfferPhase.Unavailable;
            begin.Visibility = canStart && !failed ? Visibility.Visible : Visibility.Collapsed;
            retry.Visibility = canStart && failed ? Visibility.Visible : Visibility.Collapsed;
            stop.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    private static string CompanionFailureMessage(CompanionFailureReason? reason) => reason switch
    {
        CompanionFailureReason.BluetoothUnavailable => "未找到支持蓝牙广播的适配器",
        CompanionFailureReason.BluetoothOff => "请开启电脑蓝牙后重试",
        CompanionFailureReason.AccessDenied => "Windows 已拒绝蓝牙访问",
        CompanionFailureReason.ServiceCreationFailed => "无法创建蓝牙核验服务",
        CompanionFailureReason.AdvertisingFailed => "无法启动蓝牙广播",
        CompanionFailureReason.AdvertisementIncomplete => "蓝牙广播信息不完整",
        CompanionFailureReason.AdvertisingStopped => "蓝牙广播意外停止",
        CompanionFailureReason.PhoneDisconnected => "手机连接中断，请重新连接",
        _ => "本次核验未完成",
    };
}
