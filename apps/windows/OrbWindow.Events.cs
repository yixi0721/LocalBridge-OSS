using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using LocalBridge.Windows.Connection;

namespace LocalBridge.Windows;

public partial class OrbWindow
{
    private const string PreviewValue = "LB2026";
    private string _message = "";
    private (string Id, string Name)[] _targets = [];
    private string[] _droppedPaths = [];
    private FileTransferView? _fileProgress;
    private FileTransferView? _visibleFileFeedback;
    private FileTransferView? _deferredFileFeedback;
    private string? _receivedLocation;
    private string? _deferredText;
    private bool ShowingCopyAction => _state is OrbEvent.VerificationCode or OrbEvent.Copied
        or OrbEvent.ReceivedText or OrbEvent.TextCopied;

    internal void ShowReceivedText(string text)
    {
        if (_paused || string.IsNullOrWhiteSpace(text)) return;
        // Keep the visible text stable from mouse-down to release. Only the newest
        // waiting item needs a preview; every transfer remains in history.
        if (_state is OrbEvent.VerificationCode or OrbEvent.Copied or OrbEvent.TextCopied or OrbEvent.Targets ||
            (_state == OrbEvent.ReceivedText && _pressed))
        {
            _deferredText = text;
            return;
        }
        _deferredFileFeedback ??= _visibleFileFeedback;
        _deferredText = null;
        Present(OrbEvent.ReceivedText, text);
    }

    private void CopyReceivedText()
    {
        var text = _message;
        var copied = _main.TryCopyText(text);
        if (_state != OrbEvent.ReceivedText || !ReferenceEquals(_message, text)) return;
        if (copied) Present(OrbEvent.TextCopied);
        else Present(OrbEvent.Failed, "剪贴板暂不可用");
    }

    private static string TextPreview(string text)
    {
        var line = Regex.Replace(text.Trim(), @"\s+", " ");
        var elements = StringInfo.GetTextElementEnumerator(line);
        for (var i = 0; i < 20; i++)
            if (!elements.MoveNext()) return line;
        return elements.MoveNext() ? line[..elements.ElementIndex] + "…" : line;
    }

    internal void UpdateFileTransfer(FileTransferView? progress, FileTransferView? finished)
    {
        _fileProgress = progress;
        if (_paused || _state == OrbEvent.Targets) return;
        if (ShowingCopyAction)
        {
            if (finished is not null) _deferredFileFeedback = finished;
            return;
        }
        if (finished is not null) PresentFileFeedback(finished);
        else if (progress is not null && _state == OrbEvent.Idle) Present(OrbEvent.Progress);
        else if (progress is not null && _state == OrbEvent.Progress) Refresh(animate: false);
        else if (progress is null && _state == OrbEvent.Progress) Present(OrbEvent.Idle);
    }

    private void PresentFileFeedback(FileTransferView finished)
    {
        if (finished is { Phase: TransferPhase.Failed }) Present(OrbEvent.Failed);
        else if (finished is { Incoming: true, Location: { } location })
        {
            _receivedLocation = location;
            Present(OrbEvent.Received, MainWindow.FileTitle(finished));
        }
        else Present(OrbEvent.Sent, MainWindow.FileTitle(finished));
        _visibleFileFeedback = finished;
    }

    private void RestoreTransferState()
    {
        if (!_paused && _state == OrbEvent.Copied && _main.VerificationCodeDisplay is not null)
            Present(OrbEvent.VerificationCode);
        else if (!_paused && _deferredText is { } text)
        {
            _deferredText = null;
            Present(OrbEvent.ReceivedText, text);
        }
        else if (!_paused && _deferredFileFeedback is { } finished)
        {
            _deferredFileFeedback = null;
            PresentFileFeedback(finished);
        }
        else Present(_fileProgress is null ? OrbEvent.Idle : OrbEvent.Progress);
    }

    internal void ShowVerificationCode()
    {
        if (_paused || _state is OrbEvent.Targets or OrbEvent.Copied || _main.VerificationCodeDisplay is not { } display) return;
        if (_state == OrbEvent.VerificationCode && Detail.Content is TextBlock label)
        {
            label.Text = _main.VerificationCodeCopyUnavailable ? "剪贴板暂不可用" : display;
            label.FontSize = _main.VerificationCodeCopyUnavailable ? 14 : 27;
            return;
        }
        _deferredFileFeedback ??= _visibleFileFeedback;
        if (_state == OrbEvent.ReceivedText) _deferredText ??= _message;
        Present(OrbEvent.VerificationCode);
    }

    internal void HideVerificationCode(bool blocked)
    {
        if (_state != OrbEvent.VerificationCode && !(blocked && _state == OrbEvent.Copied && !_main.Preview)) return;
        if (blocked) Present(OrbEvent.Idle);
        else RestoreTransferState();
    }

    internal void Present(OrbEvent state, string message = "")
    {
        if (_paused && state != OrbEvent.Idle) return;
        if (state == OrbEvent.PreviewCode && !_main.Preview) return;
        if (state == OrbEvent.Connected && ShowingCopyAction) return;
        if (_pressed) _cancelClick = true;
        if (state == OrbEvent.Idle) _deferredText = null;
        if (state != OrbEvent.Targets) _droppedPaths = [];
        if (state != OrbEvent.Received) _receivedLocation = null;
        _visibleFileFeedback = null;
        _timeout.Stop();
        _state = state;
        var action = state switch
        {
            OrbEvent.VerificationCode => "复制验证码",
            OrbEvent.ReceivedText => "复制完整文本",
            _ => null,
        };
        AutomationProperties.SetName(Bubble, action ?? "桌面悬浮球");
        Bubble.ToolTip = action;
        _message = message;
        Wake();
        Refresh();
        var seconds = state switch
        {
            OrbEvent.Idle or OrbEvent.Progress or OrbEvent.VerificationCode => 0,
            OrbEvent.Copied or OrbEvent.TextCopied => 1,
            OrbEvent.PreviewCode or OrbEvent.ReceivedText => 30,
            OrbEvent.Targets => 12,
            OrbEvent.Received => 8,
            _ => 3,
        };
        if (seconds == 0) return;
        _timeout.Interval = TimeSpan.FromSeconds(seconds);
        _timeout.Start();
    }

    private (double Width, double Height) PanelSize() => _state switch
    {
        OrbEvent.Targets => (240, 66 + Math.Clamp(_targets.Length, 1, 5) * 46),
        OrbEvent.PreviewCode or OrbEvent.VerificationCode => (208, 62),
        OrbEvent.ReceivedText => TextPanelSize((TextBlock)Detail.Content),
        OrbEvent.Copied or OrbEvent.TextCopied => (68, 58),
        OrbEvent.Received => (390, 64),
        OrbEvent.Progress => (252, 56),
        _ => (284, 56),
    };

    private static (double Width, double Height) TextPanelSize(TextBlock value)
    {
        // Measure the new label before the next layout pass. Fit wide glyphs in
        // the edge-anchored host without trimming a second time inside a grapheme.
        value.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var width = value.DesiredSize.Width;
        const double maxWidth = 316;
        if (width > maxWidth)
            value.LayoutTransform = new ScaleTransform(maxWidth / width, maxWidth / width);
        // Keep the full preview centered and leave room for the trailing collapse button.
        return (Math.Max(184, Math.Min(width, maxWidth) + 88), 62);
    }

    private UIElement PanelContent()
    {
        if (_state is OrbEvent.Copied or OrbEvent.TextCopied) return BridgeIcon.Draw(Glyph.Check, "Online", 27);
        if (_state == OrbEvent.ReceivedText)
        {
            var value = Text(TextPreview(_message), 17);
            value.TextTrimming = TextTrimming.None;
            value.FontFamily = FontFamily;
            AutomationProperties.SetAutomationId(value, "orb-received-text");
            return value;
        }
        if (_state == OrbEvent.VerificationCode)
        {
            var value = Text(_main.VerificationCodeDisplay ?? "", 27);
            value.FontFamily = new FontFamily("Consolas");
            AutomationProperties.SetName(value, "复制验证码");
            AutomationProperties.SetAutomationId(value, "orb-verification-code");
            return value;
        }
        if (_state == OrbEvent.PreviewCode)
        {
            var value = Text(PreviewValue, 25);
            value.FontFamily = new FontFamily("Consolas");
            AutomationProperties.SetName(value, "复制演示码");
            return value;
        }
        if (_state == OrbEvent.Targets)
        {
            var column = new StackPanel { Width = 204 };
            var title = Text("发送到", 14);
            title.Margin = new Thickness(6, 0, 0, 8);
            column.Children.Add(title);
            var choices = new StackPanel();
            foreach (var target in _targets)
                choices.Children.Add(ActionButton(target.Name, () =>
                {
                    if (_main.Preview) _main.SimulateDrop(target.Id);
                    else if (_main.QueueFilePaths(target.Id, _droppedPaths, showError: false)) RestoreTransferState();
                    else Present(OrbEvent.Failed);
                }));
            if (_targets.Length == 0)
                choices.Children.Add(ActionButton("添加设备", () => { RestoreTransferState(); _main.RevealDevices(); }));
            column.Children.Add(new ScrollViewer { MaxHeight = 215, Content = choices, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            return column;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = _state switch
        {
            OrbEvent.Received => Glyph.File,
            OrbEvent.Progress => Glyph.Transfer,
            OrbEvent.Failed => Glyph.Close,
            OrbEvent.Connected => Glyph.Phone,
            _ => Glyph.Check,
        };
        var symbol = BridgeIcon.Draw(icon, _state == OrbEvent.Failed ? "Error" : "AccentInk", 20);
        symbol.Margin = new Thickness(0, 0, 9, 0);
        row.Children.Add(symbol);
        var label = Text(_state switch
        {
            OrbEvent.Progress => _fileProgress is { } progress ? ProgressLabel(progress) : "64%   ·   8.2 MB/s",
            OrbEvent.Failed => _message.Length == 0 ? "传输失败" : _message,
            OrbEvent.Connected => _message + " 已连接",
            OrbEvent.Received => _main.Preview ? "示例文档.txt" : _message,
            _ => _main.Preview ? "演示发送完成" : "已发送",
        }, 15);
        label.MaxWidth = 166;
        if (_state == OrbEvent.Failed) label.SetResourceReference(ForegroundProperty, "Error");
        row.Children.Add(label);
        if (_state == OrbEvent.Received)
        {
            var open = ActionButton("打开所在目录", () =>
            {
                if (_main.Preview) _main.OpenPreviewLocation();
                else if (_receivedLocation is { } path) _main.OpenTransferLocation(path);
                RestoreTransferState();
            });
            open.Margin = new Thickness(15, 0, 0, 0);
            row.Children.Add(open);
        }
        return row;
    }

    private static string ProgressLabel(FileTransferView progress)
    {
        var percentage = $"{MainWindow.ProgressOf(progress) * 100:0}%";
        return progress.BytesPerSecond > 0 ? $"{percentage}  ·  {MainWindow.FormatBytes(progress.BytesPerSecond)}/s" : percentage;
    }

    private static TextBlock Text(string text, double size)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = size, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(ForegroundProperty, "Ink");
        return label;
    }

    private Button ActionButton(string name, Action action)
    {
        var button = new Button
        {
            Style = (Style)Resources["BridgeButton"], Content = name,
            Margin = new Thickness(0, 2, 0, 2), Padding = new Thickness(12, 0, 12, 0),
        };
        button.SetResourceReference(BackgroundProperty, "Tint");
        button.SetResourceReference(ForegroundProperty, "AccentInk");
        AutomationProperties.SetName(button, name);
        button.Click += (_, _) => action();
        return button;
    }

    private void OpenMenu() => Bubble.ContextMenu.IsOpen = true;

    private void HideOrb()
    {
        // The preview doesn't create a tray icon. Keep its last entry point reachable.
        if (_main.Preview && !_main.IsVisible) _main.Reveal();
        _main.SaveOrb(_options with { Enabled = false });
    }

    private void CollapsePanel()
    {
        if (_state == OrbEvent.VerificationCode) _main.DismissVerificationCode();
        else if (_state == OrbEvent.ReceivedText) RestoreTransferState();
        else Present(OrbEvent.Idle);
    }

    private void CopyPreview()
    {
        try
        {
            Clipboard.SetText(PreviewValue);
            Present(OrbEvent.Copied);
        }
        catch (ExternalException) { Present(OrbEvent.Failed, "剪贴板暂不可用"); }
    }

    private static void DragFiles(object sender, DragEventArgs args)
    {
        args.Effects = args.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        args.Handled = true;
    }

    private void DropFiles(object sender, DragEventArgs args)
    {
        var paths = MainWindow.GetDroppedFiles(args.Data);
        if (!_main.Preview && paths.Length == 0 || !args.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (_state == OrbEvent.VerificationCode) _main.DismissVerificationCode();
        args.Handled = true;
        _droppedPaths = paths;
        _targets = _main.OnlineFileTargets();
        Present(OrbEvent.Targets);
    }
}
