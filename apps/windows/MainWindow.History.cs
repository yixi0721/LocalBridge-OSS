using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using LocalBridge.Windows.Connection;

namespace LocalBridge.Windows;

public partial class MainWindow
{
    private enum HistoryFilter { All, Sent, Received, Active }

    private sealed record HistoryRow(DateTimeOffset Time, bool Incoming, FileTransferRecord? File, TextTransferRecord? Text);

    private const int HistoryPageSize = 30;
    private HistoryFilter _historyFilter;
    private int _historyLimit = HistoryPageSize;
    private IReadOnlyList<FileTransferRecord> _fileHistory = [];
    private IReadOnlyList<TextTransferRecord> _textTransfers = [];
    private StackPanel? _historyRows;
    private FrameworkElement? _historyEmpty;
    private Button? _clearHistory;
    private readonly Dictionary<string, Task<BitmapSource?>> _historyImages = new(StringComparer.OrdinalIgnoreCase);

    private bool CanSendText(string peer) => _devices.Any(device => device.Key == peer && device.TextReady);

    private void ShowTextComposer(string target)
    {
        var content = new StackPanel();
        var input = MessageField("输入文本或链接", "text-compose-input", 140);
        content.Children.Add(input);
        var issue = AddText(content, "", 13, "Error", top: 6);
        issue.Visibility = Visibility.Collapsed;
        void Report(string? message)
        {
            issue.Text = message ?? "";
            issue.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
        }
        void Send()
        {
            if (!TransferText.IsValid(input.Text)) return;
            if (_connection?.SendText(target, input.Text) is null) { Report("无法发送，请检查设备连接"); return; }
            CloseDialog();
            FocusSentHistory();
        }
        var actions = DialogActions();
        var send = Button("发送", Send, "text-compose-send", background: "Action", foreground: "White");
        send.IsEnabled = false;
        actions.Children.Add(send);
        content.Children.Add(actions);
        input.TextChanged += (_, _) =>
        {
            send.IsEnabled = TransferText.IsValid(input.Text);
            var tooLong = input.Text.Length > TransferText.MaxBytes || Encoding.UTF8.GetByteCount(input.Text) > TransferText.MaxBytes;
            Report(tooLong ? "文本超过 32 KB" : null);
        };
        input.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                args.Handled = true;
                Send();
            }
        };
        ShowDialog($"发送到 {PeerLabel(target)}", content);
        input.Focus();
    }

    private static TextBox MessageField(string label, string id, double height)
    {
        var field = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Padding = new Thickness(10), FontSize = 15, Height = height, BorderThickness = new Thickness(1)
        };
        field.SetResourceReference(ForegroundProperty, "Ink");
        field.SetResourceReference(BackgroundProperty, "Control");
        field.SetResourceReference(BorderBrushProperty, "Edge");
        field.SetResourceReference(TextBox.CaretBrushProperty, "Ink");
        AutomationProperties.SetName(field, label);
        AutomationProperties.SetAutomationId(field, id);
        return field;
    }

    private void OnTextTransfersChanged() => Dispatcher.InvokeAsync(RefreshTextTransfers, DispatcherPriority.Background);

    private void RefreshTextTransfers()
    {
        if (_windowClosed || _connection is not { } bridge || ReferenceEquals(_textTransfers, bridge.Texts.Snapshot)) return;
        var previous = _textTransfers;
        _textTransfers = bridge.Texts.Snapshot;
        UpdateFileRows();
        if (!previous.Where(item => !item.Active).SequenceEqual(_textTransfers.Where(item => !item.Active))) UpdateHistoryRows();
    }

    private void AddTransferHistory()
    {
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        _clearHistory = Button("清空记录", ConfirmClearHistory, "history-clear", background: "Transparent", foreground: "Muted");
        DockPanel.SetDock(_clearHistory, Dock.Right);
        toolbar.Children.Add(_clearHistory);
        var filters = new WrapPanel();
        foreach (var (filter, label) in new[]
        {
            (HistoryFilter.All, "全部"), (HistoryFilter.Sent, "发送"),
            (HistoryFilter.Received, "接收"), (HistoryFilter.Active, "传输中")
        })
        {
            var selected = _historyFilter == filter;
            var button = Button(label, () =>
            {
                if (_historyFilter == filter) return;
                _historyFilter = filter;
                _historyLimit = HistoryPageSize;
                Render();
                PageScroll.ScrollToTop();
            }, $"history-filter-{filter}", background: selected ? "Tint" : "Transparent", foreground: selected ? "AccentInk" : "Muted");
            button.Margin = new Thickness(0, 0, 6, 0);
            AutomationProperties.SetItemStatus(button, selected ? "已选中" : "");
            filters.Children.Add(button);
        }
        toolbar.Children.Add(filters);
        Body.Children.Add(toolbar);
        AddFileRows();
        _historyRows = new StackPanel();
        Body.Children.Add(_historyRows);
        _historyEmpty = EmptyCard(Glyph.Transfer, _historyFilter == HistoryFilter.Active ? "暂无进行中的传输" : "暂无传输记录");
        Body.Children.Add(_historyEmpty);
        UpdateHistoryRows();
    }

    private bool MatchesDirection(bool incoming) => _historyFilter switch
    {
        HistoryFilter.Sent => !incoming,
        HistoryFilter.Received => incoming,
        _ => true,
    };

    private void FocusSentHistory()
    {
        _historyFilter = HistoryFilter.Sent;
        _historyLimit = HistoryPageSize;
        if (_page != Page.Transfers) Navigate(Page.Transfers);
        else { Render(); PageScroll.ScrollToTop(); }
    }

    private IEnumerable<HistoryRow> CompletedHistory() => _fileHistory.Select(item => new HistoryRow(item.Time, item.Incoming, item, null))
        .Concat(_textTransfers.Where(item => !item.Active).Select(item => new HistoryRow(item.Time, item.Incoming, null, item)))
        .OrderByDescending(item => item.Time);

    private void PopulateTransferRows(StackPanel panel)
    {
        var files = _fileTransfers.Where(item => !IsFinished(item.Phase));
        var texts = _textTransfers.Where(item => item.Active);
        if (_page == Page.Transfers)
        {
            foreach (var item in files.Where(item => MatchesDirection(item.Incoming))) panel.Children.Add(ActiveFileCard(item));
            foreach (var item in texts.Where(item => MatchesDirection(item.Incoming))) panel.Children.Add(TextRecordCard(item));
            return;
        }

        var active = files.Select(ActiveFileCard).Concat(texts.Select(TextRecordCard)).Take(3).ToArray();
        var recent = CompletedHistory().Take(3 - active.Length).Select(BuildHistoryCard).ToArray();
        panel.Visibility = active.Length + recent.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (panel.Visibility == Visibility.Collapsed) return;
        panel.Children.Add(Label(active.Length > 0 ? "传输" : "最近传输", 17, weight: FontWeights.SemiBold));
        foreach (var card in active.Concat(recent)) panel.Children.Add(card);
    }

    private Border ActiveFileCard(FileTransferView item)
    {
        var card = Card(FileBatchContent(item), 14);
        card.Margin = new Thickness(0, 7, 0, 0);
        return card;
    }

    private Border BuildHistoryCard(HistoryRow row) => row.File is { } file ? FileRecordCard(file) : TextRecordCard(row.Text!);

    private void UpdateHistoryRows()
    {
        if (_historyRows is not { } panel) return;
        var focused = Keyboard.FocusedElement as FrameworkElement;
        var restore = focused is not null && panel.IsKeyboardFocusWithin ? AutomationProperties.GetAutomationId(focused) : null;
        panel.Children.Clear();
        if (_historyFilter != HistoryFilter.Active)
        {
            var rows = CompletedHistory().Where(item => MatchesDirection(item.Incoming)).Take(_historyLimit + 1).ToArray();
            foreach (var row in rows.Take(_historyLimit)) panel.Children.Add(BuildHistoryCard(row));
            if (rows.Length > _historyLimit)
            {
                var more = Button("显示更多", () => { _historyLimit += HistoryPageSize; UpdateHistoryRows(); }, "history-more");
                more.Margin = new Thickness(0, 10, 0, 0);
                more.HorizontalAlignment = HorizontalAlignment.Center;
                panel.Children.Add(more);
            }
        }
        if (_clearHistory is { } clear) clear.IsEnabled = _fileHistory.Count > 0 || _textTransfers.Any(item => !item.Active);
        if (!string.IsNullOrEmpty(restore)) Descendants(panel).OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetAutomationId(button) == restore)?.Focus();
        UpdateHistoryEmpty();
    }

    private void UpdateHistoryEmpty()
    {
        if (_historyEmpty is { } empty)
            empty.Visibility = (_fileRows?.Children.Count ?? 0) + (_historyRows?.Children.Count ?? 0) == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private string PeerLabel(string peer, string? savedName = null) =>
        _devices.FirstOrDefault(device => device.Key == peer)?.Name ?? savedName ?? "已配对设备";

    private static string Direction(bool incoming, string name) => incoming ? $"来自 {name}" : $"发送到 {name}";
    private static string HistoryTime(DateTimeOffset time) => time.ToLocalTime().ToString("MM-dd HH:mm");

    private Border FileRecordCard(FileTransferRecord record)
    {
        var top = Array.FindAll(record.Entries, entry => entry.Parent < 0);
        var first = top.FirstOrDefault();
        var title = first?.Name ?? "文件";
        if (top.Length > 1) title += $" 等 {top.Length} 项";
        var imageIndex = Array.FindIndex(record.Entries, entry => entry.IsPhoto);
        var image = record.Places is { } places && imageIndex >= 0 && imageIndex < places.Length ? places[imageIndex].Item : null;
        var icon = Thumbnail(image, imageIndex >= 0 ? Glyph.Photo : first?.IsDirectory == true ? Glyph.Folder : Glyph.File);
        var peer = Direction(record.Incoming, PeerLabel(record.Peer, record.PeerName));
        var metadata = record.Entries.Length == 0 ? HistoryTime(record.Time) : $"{FormatBytes(record.Size)} · {HistoryTime(record.Time)}";
        var actions = HistoryActions();
        var id = $"file-history-{record.Id:N}-{record.Incoming}";
        if (top.Length > 1 && record.Places is not null)
            AddRecordAction(actions, "查看项目", id + "-items", () => ShowFileItems(record, title));
        else
            FileLocationActions(actions, first, record.Places?.FirstOrDefault(), record.Location, id, record.Id);
        if (!record.Incoming && record.CanResend) AddRecordAction(actions, "重新发送", id + "-resend", () =>
        {
            if (_connection?.ResendFiles(record) is null) ShowMessage("无法重新发送", "请检查与原设备的配对。");
            else FocusSentHistory();
        });
        AddRecordAction(actions, "删除记录", id + "-delete", async () =>
        {
            if (_connection is { } bridge && !await bridge.Files.DeleteRecordAsync(record.Id, record.Incoming) && !_windowClosed)
                ShowMessage("无法删除记录", "请检查 LocalBridge 存储。");
        });

        var status = record.Phase == TransferPhase.Completed ? null : PhaseLabel(record.Phase, 0);
        return HistoryCard(title, peer, metadata, icon, status, actions, id);
    }

    private static StackPanel HistoryActions() => new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

    private Border HistoryCard(string title, string peer, string metadata, FrameworkElement icon, string? status, Panel actions, string id)
    {
        foreach (Button button in actions.Children)
        {
            button.FontSize = 12;
            button.Padding = new Thickness(5, 0, 5, 0);
            button.MinHeight = 36;
            button.Margin = new Thickness(button == actions.Children[0] ? 0 : 4, 0, 0, 0);
        }
        var row = new DockPanel();
        icon.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        DockPanel.SetDock(actions, Dock.Right);
        row.Children.Add(actions);
        var details = new StackPanel { Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(HistoryLine(title, status, isTitle: true));
        details.Children.Add(HistoryLine(peer, $" · {metadata}", isTitle: false));
        row.Children.Add(details);
        var card = Card(row, 8);
        card.Margin = new Thickness(0, 7, 0, 0);
        AutomationProperties.SetAutomationId(card, id);
        return card;
    }

    private static DockPanel HistoryLine(string text, string? suffix, bool isTitle)
    {
        // Reserve the status or size and timestamp before measuring the variable-length name.
        var line = new DockPanel { HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, isTitle ? 0 : 3, 0, 0) };
        if (suffix is not null)
        {
            var tail = Label(suffix, 12, "Muted");
            tail.TextWrapping = TextWrapping.NoWrap;
            tail.VerticalAlignment = VerticalAlignment.Center;
            if (isTitle) tail.Margin = new Thickness(7, 0, 0, 0);
            DockPanel.SetDock(tail, Dock.Right);
            line.Children.Add(tail);
        }
        var name = isTitle ? Label(text, 15, weight: FontWeights.SemiBold) : Label(text, 12, "Muted");
        name.TextWrapping = TextWrapping.NoWrap;
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.ToolTip = new TextBlock { Style = null, Text = text, MaxWidth = 420, TextWrapping = TextWrapping.Wrap };
        line.Children.Add(name);
        return line;
    }

    private void FileLocationActions(Panel actions, TransferEntry? item, FilePlace? place, string? fallback, string id, Guid? batch = null)
    {
        if (item is { IsDirectory: false } && place is { } original)
            AddRecordAction(actions, "打开文件", id + "-open", () => OpenRecordFile(original.Item));
        if ((place?.Directory ?? fallback) is { } directory)
            AddRecordAction(actions, item?.IsDirectory == true ? "打开文件夹" : "打开所在目录",
                batch is { } guid ? $"file-location-{guid:N}" : id + "-directory", () => OpenTransferLocation(directory));
    }

    private void ShowFileItems(FileTransferRecord record, string title)
    {
        var list = new StackPanel();
        for (var index = 0; index < record.Entries.Length; index++)
        {
            var entry = record.Entries[index];
            if (entry.Parent >= 0) continue;
            var place = record.Places is { } places && index < places.Length ? places[index] : null;
            var content = new StackPanel();
            AddText(content, entry.Name, 14, weight: FontWeights.SemiBold);
            if (place?.Directory is { } directory) AddText(content, directory, 12, "Muted", top: 3);
            var actions = RecordActions();
            FileLocationActions(actions, entry, place, null, $"file-item-{index}");
            if (actions.Children.Count > 0) content.Children.Add(actions);
            var card = Card(content, 11, "Control");
            card.Margin = new Thickness(0, 0, 0, 6);
            list.Children.Add(card);
        }
        ShowDialog(title, new ScrollViewer { Content = list, MaxHeight = 294, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
    }

    private Border TextRecordCard(TextTransferRecord record)
    {
        var id = $"text-history-{record.Id:N}-{record.Incoming}";
        var link = TransferText.WebLink(record.Text);
        var preview = record.Text.AsSpan().TrimStart();
        var end = preview.IndexOfAny('\r', '\n');
        var title = preview[..Math.Min(160, end < 0 ? preview.Length : end)].ToString();
        Panel actions = record.Active ? RecordActions() : HistoryActions();
        if (link is not null) AddRecordAction(actions, "打开链接", id + "-open", () => OpenRecordTarget(link.AbsoluteUri, "链接"));
        else AddRecordAction(actions, "查看文本", id + "-view", () => ShowTextRecord(record));
        AddRecordAction(actions, "复制", id + "-copy", () => CopyText(record.Text));
        if (!record.Active)
        {
            if (!record.Incoming && CanSendText(record.Peer)) AddRecordAction(actions, "重新发送", id + "-resend", () =>
            {
                if (_connection?.SendText(record.Peer, record.Text) is null) ShowMessage("无法重新发送", "请检查设备连接。");
                else FocusSentHistory();
            });
            AddRecordAction(actions, "删除记录", id + "-delete", async () =>
            {
                if (_connection is { } bridge && !await bridge.Texts.DeleteRecordAsync(record) && !_windowClosed)
                    ShowMessage("无法删除记录", "请检查 LocalBridge 存储。");
            });
        }
        var peer = Direction(record.Incoming, PeerLabel(record.Peer, record.PeerName));
        var time = HistoryTime(record.Time);
        if (record.Active) return ActiveTextCard(title, peer, time, actions, id);
        var status = record.Phase == TransferPhase.Completed ? null : PhaseLabel(record.Phase, 0);
        return HistoryCard(title, peer, time, IconTile(Glyph.Text, 42), status, actions, id);
    }

    private void ShowTextRecord(TextTransferRecord record)
    {
        var panel = new StackPanel();
        var text = MessageField("文本内容", "history-message", 185);
        text.Text = record.Text;
        text.IsReadOnly = true;
        panel.Children.Add(text);
        var actions = DialogActions();
        actions.Children.Add(Button("复制", () => CopyText(record.Text), "history-message-copy", background: "Action", foreground: "White"));
        panel.Children.Add(actions);
        ShowDialog("文本", panel);
    }

    private void CopyText(string text)
    {
        if (!TryCopyText(text)) ShowMessage("无法复制", "请重试。");
    }

    internal bool TryCopyText(string text)
    {
        try { _copyTransferText(text); return true; }
        catch (ExternalException) { return false; }
    }

    private void ConfirmClearHistory()
    {
        var content = new StackPanel();
        var actions = DialogActions();
        actions.Children.Add(Button("取消", CloseDialog, "history-clear-cancel"));
        var confirm = Button("清空", async () =>
        {
            CloseDialog();
            if (_connection is { } bridge && !await bridge.ClearHistoryAsync() && !_windowClosed)
                ShowMessage("无法清空记录", "请重试。");
        }, "history-clear-confirm", background: "Action", foreground: "White");
        confirm.Margin = new Thickness(8, 0, 0, 0);
        actions.Children.Add(confirm);
        content.Children.Add(actions);
        ShowDialog("清空传输记录？", content);
    }

    private static WrapPanel RecordActions() => new() { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 7, 0, 0) };

    private void AddRecordAction(Panel panel, string text, string id, Action action)
    {
        var button = Button(text, action, id);
        button.Margin = new Thickness(5, 3, 0, 0);
        panel.Children.Add(button);
    }

    private Border ActiveTextCard(string title, string peer, string metadata, Panel actions, string id)
    {
        var content = new StackPanel();
        var row = new DockPanel();
        var icon = IconTile(Glyph.Text, 42);
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        var label = Label("等待确认", 13, "Muted");
        label.VerticalAlignment = VerticalAlignment.Center;
        label.Margin = new Thickness(7, 0, 0, 0);
        DockPanel.SetDock(label, Dock.Right);
        row.Children.Add(label);
        var details = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var name = AddText(details, title, 15, weight: FontWeights.SemiBold);
        name.TextTrimming = TextTrimming.CharacterEllipsis;
        name.TextWrapping = TextWrapping.NoWrap;
        var summary = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        var properties = Label(metadata, 13, "Muted");
        properties.Margin = new Thickness(10, 0, 0, 0);
        DockPanel.SetDock(properties, Dock.Right);
        summary.Children.Add(properties);
        var caption = AddText(summary, peer, 13, "Muted");
        caption.TextWrapping = TextWrapping.NoWrap;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        details.Children.Add(summary);
        row.Children.Add(details);
        content.Children.Add(row);
        if (actions.Children.Count > 0) content.Children.Add(actions);
        var card = Card(content, 13);
        card.Margin = new Thickness(0, 7, 0, 0);
        AutomationProperties.SetAutomationId(card, id);
        return card;
    }

    private FrameworkElement Thumbnail(string? path, Glyph fallback)
    {
        var tile = IconTile(fallback, 42);
        if (path is null) return tile;
        if (!_historyImages.TryGetValue(path, out var loading))
        {
            if (_historyImages.Count >= 96) _historyImages.Clear();
            _historyImages[path] = loading = Task.Run(() => LoadThumbnail(path));
        }
        _ = DisplayThumbnailAsync(tile, loading);
        return tile;
    }

    private static BitmapSource? LoadThumbnail(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = file;
            bitmap.DecodePixelWidth = 84;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or FormatException)
        {
            return null;
        }
    }

    private static async Task DisplayThumbnailAsync(Border tile, Task<BitmapSource?> loading)
    {
        if (await loading is { } bitmap)
        {
            var brush = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            tile.Background = brush;
            tile.Child = null;
        }
    }

    private void OpenRecordFile(string path)
    {
        if (!File.Exists(path)) { ShowMessage("无法打开文件", "原文件已移动或不可访问。"); return; }
        OpenRecordTarget(path, "文件");
    }

    private void OpenRecordTarget(string target, string type)
    {
        try { _openTransferTarget(target); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        {
            ShowMessage($"无法打开{type}", "请检查系统打开方式。");
        }
    }
}
