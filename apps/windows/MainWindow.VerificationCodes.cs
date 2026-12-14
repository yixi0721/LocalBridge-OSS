using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using LocalBridge.Windows.Connection;

namespace LocalBridge.Windows;

public partial class MainWindow
{
    private sealed class ArrivingCode(VerificationCode code)
    {
        public VerificationCode Code { get; } = code;
        public long Received { get; } = Environment.TickCount64;
    }

    private HwndSource? _verificationSource;
    private WindowsSessionStatus? _verificationSession;
    private VerificationCodeNotification? _verificationNotification;
    private VerificationCodeInbox? _verificationInbox;
    private DispatcherTimer? _verificationTimer;
    private ArrivingCode? _arrivingCode;
    private TextBlock? _temporaryCode;
    private Button? _temporaryCopy;
    private IInputElement? _verificationFocus;
    private long _temporaryCopiedUntil;
    private long _copyUnavailableUntil;
    private bool _verificationNotified;

    internal string? VerificationCodeDisplay => _verificationInbox?.Display;
    internal bool VerificationCodeCopyUnavailable => Environment.TickCount64 < _copyUnavailableUntil;

    private void InitializeVerificationCodes()
    {
        // A login launch creates the HWND before the hidden window has a visual source.
        if (HwndSource.FromHwnd(new WindowInteropHelper(this).Handle) is not { } source) return;
        _verificationSource = source;
        var clipboard = new VerificationCodeClipboard(source.Handle);
        _verificationInbox = new((peer, association) => _connection?.IsVerificationCodeAuthorized(peer, association) == true,
            clipboard.Write, clipboard.ClearIfOwned);
        _verificationSession = new(source.Handle);
        _verificationInbox.SetUnlocked(_verificationSession.Unlocked);
        _verificationNotification = new(source.Handle);
        _verificationNotification.Clicked += OpenTemporaryVerificationCode;
        source.AddHook(VerificationCodeWindowMessage);
        _verificationTimer = new DispatcherTimer(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(125) };
        _verificationTimer.Tick += (_, _) => RefreshVerificationCode();
    }

    private nint VerificationCodeWindowMessage(nint window, int message, nint reason, nint detail, ref bool handled)
    {
        if (_verificationSession?.Update(message, reason) == true)
        {
            if (!_verificationSession.Unlocked) Interlocked.Exchange(ref _arrivingCode, null);
            _verificationInbox?.SetUnlocked(_verificationSession.Unlocked);
            RefreshVerificationCode();
        }
        if (_verificationNotification?.HandleMessage(message, reason, detail) == true) handled = true;
        return 0;
    }

    private void OnVerificationCodeReceived(VerificationCode code)
    {
        // Retain at most the latest arrival while the UI thread is busy.
        if (Interlocked.Exchange(ref _arrivingCode, new(code)) is not null) return;
        Dispatcher.InvokeAsync(PresentArrivingVerificationCode, DispatcherPriority.Input);
    }

    private void PresentArrivingVerificationCode()
    {
        var arriving = Interlocked.Exchange(ref _arrivingCode, null);
        if (arriving is null || Environment.TickCount64 - arriving.Received > 2_000 ||
            _verificationInbox?.Receive(arriving.Code, _preferences.VerificationCodeDisplaySeconds, OrbDesktop.ForegroundFullScreen()) != true)
            return;

        _verificationNotified = false;
        _temporaryCopiedUntil = _copyUnavailableUntil = 0;
        RefreshVerificationCode();
    }

    private void RefreshVerificationCode()
    {
        if (_verificationInbox is not { } inbox || _verificationTimer is not { } timer) return;
        var blocked = _verificationSession?.Unlocked != true || (inbox.HasPending || _temporaryCopiedUntil != 0) && OrbDesktop.ForegroundFullScreen();
        inbox.PrivacyMode = _preferences.VerificationCodePrivacy;
        inbox.Refresh(blocked);

        if (inbox.Display is { } display)
        {
            if (_temporaryCode is not null)
            {
                UpdateTemporaryVerificationCode(display);
                HideVerificationNotification();
            }
            else if (_orb is { } orb)
            {
                HideVerificationNotification();
                orb.ShowVerificationCode();
            }
            else if (!_verificationNotified)
            {
                _verificationNotification?.Show();
                _verificationNotified = true;
            }
        }
        else
        {
            HideVerificationNotification();
            _orb?.HideVerificationCode(blocked);
            if (blocked || Environment.TickCount64 >= _temporaryCopiedUntil) CloseTemporaryVerificationCode();
        }

        if (inbox.HasWork || _temporaryCopiedUntil != 0) timer.Start();
        else timer.Stop();
    }

    private void HideVerificationNotification()
    {
        _verificationNotification?.Dismiss();
        _verificationNotified = false;
    }

    private void OpenTemporaryVerificationCode()
    {
        RefreshVerificationCode();
        if (_verificationInbox?.Display is not { } display || _verificationSession?.Unlocked != true) return;
        Reveal();
        if (_temporaryCode is not null) return;
        _verificationFocus = Keyboard.FocusedElement;
        var layout = new StackPanel();
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        var close = Button("关闭", DismissVerificationCode, "verification-close", Glyph.Close);
        DockPanel.SetDock(close, Dock.Right);
        head.Children.Add(close);
        var title = Label("验证码", 20, weight: FontWeights.SemiBold);
        title.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(title);
        layout.Children.Add(head);
        _temporaryCode = Label(display, 28, "AccentInk", FontWeights.SemiBold);
        _temporaryCode.FontFamily = new FontFamily("Consolas");
        _temporaryCode.HorizontalAlignment = HorizontalAlignment.Center;
        _temporaryCopy = Button("复制验证码", CopyVerificationCode, "verification-copy", null, "Tint", "AccentInk");
        _temporaryCopy.Content = _temporaryCode;
        _temporaryCopy.ToolTip = "复制验证码";
        _temporaryCopy.MinHeight = 52;
        layout.Children.Add(_temporaryCopy);
        var card = Card(layout, 18);
        card.Width = 304;
        card.HorizontalAlignment = HorizontalAlignment.Center;
        card.VerticalAlignment = VerticalAlignment.Center;
        VerificationCodeLayer.Children.Add(card);
        VerificationCodeLayer.Visibility = Visibility.Visible;
        UpdateDialogBackdrop();
        _temporaryCopy.Focus();
        HideVerificationNotification();
    }

    private void UpdateTemporaryVerificationCode(string display)
    {
        if (_temporaryCode is null || _temporaryCopy is null) return;
        _temporaryCode.Text = VerificationCodeCopyUnavailable ? "剪贴板暂不可用" : display;
        _temporaryCode.FontSize = VerificationCodeCopyUnavailable ? 16 : 28;
        if (_temporaryCopy.Content != _temporaryCode) _temporaryCopy.Content = _temporaryCode;
        AutomationProperties.SetName(_temporaryCopy, "复制验证码");
        _temporaryCopy.IsEnabled = true;
    }

    private void CloseTemporaryVerificationCode()
    {
        _temporaryCopiedUntil = 0;
        if (_temporaryCode is null) return;
        _temporaryCode.Text = "";
        VerificationCodeLayer.Children.Clear();
        VerificationCodeLayer.Visibility = Visibility.Collapsed;
        UpdateDialogBackdrop();
        _temporaryCode = null;
        _temporaryCopy = null;
        _verificationFocus?.Focus();
        _verificationFocus = null;
        if (!_windowClosed && !_preview) Dispatcher.InvokeAsync(OfferFilePrompt);
    }

    internal void DismissVerificationCode()
    {
        _verificationInbox?.Dismiss();
        CloseTemporaryVerificationCode();
        RefreshVerificationCode();
    }

    internal void CopyVerificationCode()
    {
        if (_verificationInbox?.Copy(OrbDesktop.ForegroundFullScreen()) == true)
        {
            if (_temporaryCopy is not null && _temporaryCode is not null)
            {
                _temporaryCode.Text = "";
                _temporaryCopy.Content = BridgeIcon.Draw(Glyph.Check, "Online", 26);
                _temporaryCopy.IsEnabled = false;
                AutomationProperties.SetName(_temporaryCopy, "已复制");
                _temporaryCopiedUntil = Environment.TickCount64 + 750;
            }
            else _orb?.Present(OrbEvent.Copied);
        }
        else if (_verificationInbox?.HasPending == true) _copyUnavailableUntil = Environment.TickCount64 + 1_150;
        RefreshVerificationCode();
    }

    private void CloseVerificationCodes()
    {
        if (_verificationInbox is null) return;
        Interlocked.Exchange(ref _arrivingCode, null);
        _verificationInbox.SetUnlocked(false);
        _verificationTimer?.Stop();
        _verificationNotification?.Dispose();
        _verificationSession?.Dispose();
        _verificationSource?.RemoveHook(VerificationCodeWindowMessage);
        _orb?.HideVerificationCode(blocked: true);
        CloseTemporaryVerificationCode();
        _verificationInbox = null;
    }

    private void RenderVerificationCodeSettings()
    {
        Section("验证码", 24);
        var panel = new StackPanel();
        Body.Children.Add(Card(panel, 12));
        var row = new DockPanel { Margin = new Thickness(6, 4, 6, 4) };
        var inputRow = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(inputRow, Dock.Right);
        row.Children.Add(inputRow);
        var current = Math.Clamp(_preferences.VerificationCodeDisplaySeconds, VerificationCodeInbox.MinDisplaySeconds,
            VerificationCodeInbox.MaxDisplaySeconds);
        var field = new TextBox
        {
            Text = current.ToString(CultureInfo.InvariantCulture), Width = 48, Height = 34, MaxLength = 3,
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        field.SetResourceReference(BackgroundProperty, "Control");
        field.SetResourceReference(ForegroundProperty, "Ink");
        field.SetResourceReference(BorderBrushProperty, "Edge");
        AutomationProperties.SetName(field, "展示秒数");
        AutomationProperties.SetAutomationId(field, "verification-duration");
        var unit = Label("秒", 13, "Muted");
        unit.Margin = new Thickness(7, 0, 7, 0);
        unit.VerticalAlignment = VerticalAlignment.Center;
        var title = Label("展示时长", 14);
        title.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(title);
        var error = Label("请输入 5–120 秒", 13, "Error");
        error.Margin = new Thickness(6, 1, 6, 4);
        error.Visibility = Visibility.Collapsed;
        void ApplyDuration()
        {
            if (!int.TryParse(field.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ||
                seconds < VerificationCodeInbox.MinDisplaySeconds || seconds > VerificationCodeInbox.MaxDisplaySeconds)
            {
                error.Visibility = Visibility.Visible;
                field.Focus();
                return;
            }
            SavePreferences(_preferences with { VerificationCodeDisplaySeconds = seconds });
        }
        var apply = Button("保存", ApplyDuration, "verification-duration-save");
        apply.IsEnabled = false;
        field.TextChanged += (_, _) =>
        {
            apply.IsEnabled = field.Text != current.ToString(CultureInfo.InvariantCulture);
            error.Visibility = Visibility.Collapsed;
        };
        field.KeyDown += (_, args) => { if (args.Key == Key.Enter && apply.IsEnabled) { args.Handled = true; ApplyDuration(); } };
        inputRow.Children.Add(field);
        inputRow.Children.Add(unit);
        inputRow.Children.Add(apply);
        panel.Children.Add(row);
        panel.Children.Add(error);
        var privacy = new ToggleButton
        {
            Content = Label("隐私模式", 14), Style = (Style)FindResource("OrbSwitch"),
            IsChecked = _preferences.VerificationCodePrivacy, Margin = new Thickness(6, 4, 6, 4),
            ToolTip = "隐藏验证码数字，仍可点击复制",
        };
        AutomationProperties.SetName(privacy, "隐私模式");
        AutomationProperties.SetAutomationId(privacy, "verification-privacy");
        privacy.Click += (_, _) => SavePreferences(_preferences with { VerificationCodePrivacy = privacy.IsChecked == true });
        panel.Children.Add(privacy);
    }
}
