using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using LocalBridge.Windows.Connection;
using Microsoft.Win32;

namespace LocalBridge.Windows;

public partial class MainWindow
{
    private readonly HashSet<Guid> _offeredFilePrompts = [];
    private readonly HashSet<Guid> _fileActivationAttempts = [];
    private Guid? _flashingFilePrompt;
    private DispatcherTimer? _fileAttentionTimer;
    private IReadOnlyList<FileTransferView> _fileTransfers = [];
    private StackPanel? _fileRows;
    private FrameworkElement? _filePrompt;
    private Guid? _filePromptId;
    private bool _filePickerOpen;
    private readonly Queue<string[]> _explorerRequests = new();
    private StackPanel? _explorerView;
    private StackPanel? _explorerButtons;
    private (string Id, string Name)[] _explorerDevices = [];
    private string? _explorerNotice;

    private static ReceiveTarget ConfiguredReceiveTarget(bool photos)
    {
        var settings = BridgePreferences.Load();
        return new(settings.ReceiveFolder(photos), settings.ConfiguredFolder(photos) is null);
    }

    private void InitializeFileInput()
    {
        AllowDrop = true;
        PreviewDragOver += (_, e) =>
        {
            e.Effects = FileInputAvailable() &&
                e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        PreviewDrop += (_, e) =>
        {
            if (!FileInputAvailable() || GetDroppedFiles(e.Data) is not { Length: > 0 } paths) return;
            e.Handled = true;
            SendDroppedPaths(paths);
        };
        // Reveal can activate synchronously. Wait until the caller has finished opening its own UI.
        Activated += (_, _) => Dispatcher.InvokeAsync(OfferFilePrompt, DispatcherPriority.Background);
        Closed += (_, _) => StopFileAttention();
    }

    internal static string[] GetDroppedFiles(IDataObject data) => data.GetData(DataFormats.FileDrop) as string[] ?? [];

    private bool FileInputAvailable() => !_windowClosed && !_filePickerOpen &&
        DialogLayer.Visibility != Visibility.Visible && ClosePromptLayer.Visibility != Visibility.Visible &&
        VerificationCodeLayer.Visibility != Visibility.Visible;

    private bool TryPasteFiles()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList()) return false;
            var paths = Clipboard.GetFileDropList().Cast<string>().ToArray();
            if (paths.Length == 0) return false;
            SendDroppedPaths(paths);
            return true;
        }
        catch (ExternalException) { return false; }
    }

    private void PickSendPaths(string target, bool folders)
    {
        _filePickerOpen = true;
        try
        {
            if (folders)
            {
                var picker = new OpenFolderDialog { Title = "选择要发送的文件夹", Multiselect = true };
                if (picker.ShowDialog(this) == true) QueueFilePaths(target, picker.FolderNames);
            }
            else
            {
                var picker = new OpenFileDialog { Title = "选择要发送的文件", Multiselect = true };
                if (picker.ShowDialog(this) == true) QueueFilePaths(target, picker.FileNames);
            }
        }
        finally
        {
            _filePickerOpen = false;
            OfferFilePrompt();
        }
    }

    internal bool SendFromExplorer(string[] paths)
    {
        if (_windowClosed || _explorerRequests.Count >= 32) return false;
        _explorerRequests.Enqueue(paths);
        Reveal();
        OfferExplorerSend();
        return true;
    }

    private void OfferExplorerSend()
    {
        if (!FileInputAvailable() || !IsVisible || !_explorerRequests.TryPeek(out var paths)) return;
        _explorerView = new StackPanel();
        var description = paths.Length == 1 ? Path.GetFileName(Path.TrimEndingDirectorySeparator(paths[0])) : $"{paths.Length} 个项目";
        if (!string.IsNullOrWhiteSpace(description))
        {
            var label = AddText(_explorerView, description, 13, "Muted");
            label.Margin = new Thickness(0, 0, 0, 12);
            label.TextWrapping = TextWrapping.NoWrap;
            label.TextTrimming = TextTrimming.CharacterEllipsis;
        }
        _explorerButtons = new StackPanel();
        _explorerView.Children.Add(new ScrollViewer
        {
            Content = _explorerButtons, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        });
        _explorerNotice = null;
        _explorerDevices = [];
        RefreshExplorerTargets();
        ShowDialog("发送到", _explorerView, () =>
        {
            _explorerView = _explorerButtons = null;
            _explorerRequests.Dequeue();
        });
    }

    private void RefreshExplorerTargets()
    {
        if (_explorerView is null || _explorerButtons is not { } panel || !_explorerRequests.TryPeek(out var paths)) return;
        var devices = OnlineFileTargets();
        var notice = devices.Length > 0 ? "" : _connectionFailed ? "连接不可用" : _connection is null ? "正在启动连接…" : "等待设备上线";
        if (notice == _explorerNotice && devices.SequenceEqual(_explorerDevices)) return;
        _explorerNotice = notice;
        _explorerDevices = devices;
        panel.Children.Clear();
        if (devices.Length == 0)
        {
            AddText(panel, notice, 14, "Muted");
            if (_connectionFailed || _connection is not null)
            {
                var reconnect = Button("重新连接", ReconnectDevices, "explorer-reconnect", Glyph.Transfer);
                reconnect.HorizontalAlignment = HorizontalAlignment.Left;
                reconnect.Margin = new Thickness(0, 10, 0, 0);
                panel.Children.Add(reconnect);
            }
            return;
        }

        foreach (var device in devices)
        {
            var button = Button(device.Name, () =>
            {
                CloseDialog();
                QueueFilePaths(device.Id, paths);
            }, "explorer-send-" + device.Id, Glyph.Phone);
            button.Margin = new Thickness(0, 0, 0, 6);
            panel.Children.Add(button);
        }
    }

    private void SendDroppedPaths(string[] paths)
    {
        if (_selected is { } target) { QueueFilePaths(target, paths); return; }
        var online = OnlineFileTargets();
        if (online.Length == 0) { ShowMessage("设备离线", "连接设备后即可发送文件。"); return; }
        var list = new StackPanel();
        foreach (var device in online)
        {
            var button = Button(device.Name, () =>
            {
                CloseDialog();
                QueueFilePaths(device.Id, paths);
            }, "send-to-" + device.Id, Glyph.Phone);
            button.Margin = new Thickness(0, 0, 0, 6);
            list.Children.Add(button);
        }
        ShowDialog("发送到", new ScrollViewer { MaxHeight = 310, Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
    }

    internal (string Id, string Name)[] OnlineFileTargets() => _devices.Where(device => device.Online)
        .Select(device => (device.Key, device.Name)).ToArray();

    internal bool QueueFilePaths(string target, string[] paths, bool showError = true)
    {
        if (_connection?.SendFiles(target, paths) is not null) return true;
        if (showError) ShowMessage("无法发送", "请检查所选设备和文件。");
        return false;
    }

    private void OnFileTransfersChanged() => Dispatcher.InvokeAsync(RefreshFileTransfers, DispatcherPriority.Background);

    private void RefreshFileTransfers()
    {
        if (_windowClosed || _connection is null) return;
        var before = _fileTransfers;
        _fileTransfers = _connection.Files.Snapshot;
        var historyChanged = !ReferenceEquals(_fileHistory, _connection.Files.History);
        _fileHistory = _connection.Files.History;
        if (ReferenceEquals(_fileTransfers, before) && !historyChanged) return;
        UpdateFileRows();
        if (historyChanged) UpdateHistoryRows();

        var finished = _fileTransfers.FirstOrDefault(item =>
            (item.Phase is TransferPhase.Completed or TransferPhase.Failed) &&
            before.Any(old => old.Id == item.Id && old.Incoming == item.Incoming && !IsFinished(old.Phase)));
        var progress = _fileTransfers.FirstOrDefault(item => item.Phase == TransferPhase.Transferring);
        _orb?.UpdateFileTransfer(progress, finished);

        if (_offeredFilePrompts.Count != 0 || _fileActivationAttempts.Count != 0)
        {
            var pending = _fileTransfers.Where(NeedsFileApproval).Select(item => item.Id).ToHashSet();
            _offeredFilePrompts.IntersectWith(pending);
            _fileActivationAttempts.IntersectWith(pending);
            if (_filePromptId is { } id && !pending.Contains(id) && _filePrompt is not null && DialogLayer.IsAncestorOf(_filePrompt))
                CloseDialog();
        }
        OfferFilePrompt();
    }

    private static bool NeedsFileApproval(FileTransferView item) =>
        item.Incoming && item.Phase == TransferPhase.AwaitingApproval;

    private void OfferFilePrompt()
    {
        if (_windowClosed) return;
        // The transfer snapshot is newest first. Keep the oldest eligible batch at the front.
        var batch = _fileTransfers.LastOrDefault(item => NeedsFileApproval(item) &&
            !_offeredFilePrompts.Contains(item.Id) && _devices.Any(device => device.Online && device.Key == item.Peer));
        var foreground = WindowsTaskbarAttention.IsForeground(this);
        if (_flashingFilePrompt is not null && (foreground || _flashingFilePrompt != batch?.Id))
            StopFileAttention();
        if (!FileInputAvailable()) return;
        if (batch is null) { OfferExplorerSend(); return; }

        if (!foreground)
        {
            if (_fileActivationAttempts.Add(batch.Id)) Reveal();
            if (!WindowsTaskbarAttention.IsForeground(this))
            {
                StartFileAttention(batch.Id);
                return;
            }
        }
        _offeredFilePrompts.Add(batch.Id);
        _filePromptId = batch.Id;
        _filePrompt = FileBatchContent(batch, inPrompt: true);
        ShowDialog("接收文件", _filePrompt, () => { _filePrompt = null; _filePromptId = null; });
    }

    private void StartFileAttention(Guid batchId)
    {
        if (_flashingFilePrompt is not null || !WindowsTaskbarAttention.Start(this)) return;
        _flashingFilePrompt = batchId;
        if (_fileAttentionTimer is null)
        {
            _fileAttentionTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
            // The taskbar can bring the window forward while WPF still considers it active.
            _fileAttentionTimer.Tick += (_, _) =>
            {
                if (WindowsTaskbarAttention.IsForeground(this)) OfferFilePrompt();
            };
        }
        _fileAttentionTimer.Start();
    }

    private void StopFileAttention()
    {
        _fileAttentionTimer?.Stop();
        if (_flashingFilePrompt is null) return;
        WindowsTaskbarAttention.Stop(this);
        _flashingFilePrompt = null;
    }

    private void AddFileRows()
    {
        _fileRows = new StackPanel { Margin = _page == Page.Home ? new Thickness(0, 24, 0, 0) : new Thickness(0) };
        Body.Children.Add(_fileRows);
        UpdateFileRows();
    }

    private void UpdateFileRows()
    {
        if (_fileRows is not { } panel) return;
        var focused = Keyboard.FocusedElement as FrameworkElement;
        var restore = focused is not null && panel.IsKeyboardFocusWithin ? AutomationProperties.GetAutomationId(focused) : null;
        panel.Children.Clear();
        PopulateTransferRows(panel);
        if (!string.IsNullOrEmpty(restore)) Descendants(panel).OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == restore)?.Focus();
        UpdateHistoryEmpty();
    }

    private FrameworkElement FileBatchContent(FileTransferView item, bool inPrompt = false)
    {
        var content = new StackPanel();
        var row = new DockPanel();
        var icon = IconTile(item.Phase == TransferPhase.Completed ? Glyph.Check : Glyph.File);
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var progress = ProgressOf(item);
        var status = Label(PhaseLabel(item.Phase, progress), 13, item.Phase == TransferPhase.Failed ? "Error" : "AccentInk", FontWeights.SemiBold);
        status.Margin = new Thickness(8, 0, 0, 0);
        status.VerticalAlignment = VerticalAlignment.Center;
        if (!inPrompt) { DockPanel.SetDock(status, Dock.Right); row.Children.Add(status); }
        var detail = new StackPanel { Margin = new Thickness(12, 0, 0, 0) };
        var title = AddText(detail, FileTitle(item), 15, weight: FontWeights.SemiBold);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.TextWrapping = TextWrapping.NoWrap;
        title.ToolTip = item.Name;
        var device = _devices.FirstOrDefault(candidate => candidate.Key == item.Peer)?.Name ?? "已配对设备";
        var metadata = item.Incoming ? $"来自 {device}" : $"发送到 {device}";
        if (item.Items > 0) metadata += $"  ·  {FormatBytes(item.Total)}";
        AddText(detail, metadata, 13, "Muted", top: 4);
        row.Children.Add(detail);
        content.Children.Add(row);

        if (item.Phase is TransferPhase.Transferring or TransferPhase.Paused)
        {
            var bar = new ProgressBar { Height = 5, Value = progress * 100, Margin = new Thickness(0, 9, 0, 0), BorderThickness = new Thickness(0) };
            bar.SetResourceReference(ForegroundProperty, "Accent");
            bar.SetResourceReference(BackgroundProperty, "Control");
            AutomationProperties.SetName(bar, "传输进度");
            content.Children.Add(bar);
            if (item.BytesPerSecond > 0) AddText(content, TransferRate(item), 12, "Muted", top: 6);
        }

        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        void Action(string label, string id, Action run, bool primary = false)
        {
            var button = Button(label, run, $"file-{id}-{item.Id:N}", background: primary ? "Action" : "Control", foreground: primary ? "White" : "Ink");
            button.Margin = new Thickness(6, 3, 0, 0);
            buttons.Children.Add(button);
        }
        var files = _connection?.Files;
        void Respond(bool accept)
        {
            if (DialogLayer.Visibility == Visibility.Visible && _filePrompt?.IsLoaded == true) CloseDialog();
            files?.Approve(item.Id, accept);
        }
        switch (item.Phase)
        {
            case TransferPhase.AwaitingApproval:
                Action("拒绝", "reject", () => Respond(false));
                Action("接收", "accept", () => Respond(true), primary: true);
                break;
            case TransferPhase.DirectoryUnavailable:
                Action("重试", "retry", () => files?.Resume(item.Id));
                Action("选择临时目录", "temporary", () => PickTemporaryTarget(item.Id), primary: true);
                break;
            case TransferPhase.Transferring:
                Action("暂停", "pause", () => files?.Pause(item.Id));
                break;
            case TransferPhase.Paused:
                Action("继续", "resume", () => files?.Resume(item.Id), primary: true);
                break;
        }
        if (!IsFinished(item.Phase) && item.Phase != TransferPhase.AwaitingApproval &&
            (item.Phase != TransferPhase.Saving || !item.Incoming))
            Action("取消", "cancel", () => files?.Cancel(item.Id));
        if (buttons.Children.Count > 0) content.Children.Add(buttons);
        return content;
    }

    private void PickTemporaryTarget(Guid id)
    {
        _filePickerOpen = true;
        try
        {
            var picker = new OpenFolderDialog { Title = "选择本次接收目录" };
            if (picker.ShowDialog(this) == true) _connection?.Files.Resume(id, picker.FolderName);
        }
        finally { _filePickerOpen = false; OfferFilePrompt(); }
    }

    internal void OpenTransferLocation(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();
            _openTransferTarget(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            ShowMessage("无法打开目录", "原保存位置不可用。");
        }
    }

    private static bool IsFinished(TransferPhase phase) => phase is TransferPhase.Completed or TransferPhase.Canceled or TransferPhase.Failed or TransferPhase.Rejected;

    internal static double ProgressOf(FileTransferView item) => item.Total > 0 ? Math.Clamp((double)item.Bytes / item.Total, 0, 1) : 0;
    internal static string FileTitle(FileTransferView item) => item.Items > 1 ? $"{item.Name} 等 {item.Items} 项" : item.Name.Length > 0 ? item.Name : "文件";

    internal static string FormatBytes(double bytes)
    {
        var units = new[] { "B", "KB", "MB", "GB", "TB", "PB" };
        var unit = 0;
        while (bytes >= 1024 && unit < units.Length - 1) { bytes /= 1024; unit++; }
        return $"{bytes:0.#} {units[unit]}";
    }

    private static string TransferRate(FileTransferView item)
    {
        var rate = $"{FormatBytes(item.BytesPerSecond)}/s";
        var seconds = Math.Max(1, Math.Ceiling((item.Total - item.Bytes) / item.BytesPerSecond));
        var time = seconds < 60 ? $"{seconds:0} 秒" : seconds < 3600 ? $"{Math.Ceiling(seconds / 60):0} 分钟" : $"{seconds / 3600:0.#} 小时";
        return $"{rate}  ·  约 {time}";
    }

    private static string PhaseLabel(TransferPhase phase, double progress) => phase switch
    {
        TransferPhase.Preparing => "准备中",
        TransferPhase.Queued => "排队中",
        TransferPhase.Reconnecting => "等待重连",
        TransferPhase.AwaitingApproval => "待接收",
        TransferPhase.WaitingForReceiver => "等待对方接收",
        TransferPhase.Transferring => $"{progress * 100:0}%",
        TransferPhase.Paused or TransferPhase.RemotePaused => "已暂停",
        TransferPhase.DirectoryUnavailable => "接收目录不可用",
        TransferPhase.RemoteDirectoryUnavailable => "对方目录不可用",
        TransferPhase.Saving => "正在保存",
        TransferPhase.Completed => "已完成",
        TransferPhase.Rejected => "已拒绝",
        TransferPhase.Canceled => "已取消",
        _ => "传输失败",
    };
}
