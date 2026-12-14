using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;

namespace LocalBridge.Windows;

public partial class MainWindow
{
    private IInputElement? _closePromptFocus;

    internal void StartInTray()
    {
        new WindowInteropHelper(this).EnsureHandle();
        SyncOrb();
        _ = StartConnectionAsync();
    }

    internal void RequestWindowClose(Action exit)
    {
        CancelPendingCompanion();
        if (VerificationCodeLayer.Visibility == Visibility.Visible) DismissVerificationCode();
        if (_preferences.CloseAction == WindowCloseAction.Background) { Hide(); return; }
        if (_preferences.CloseAction == WindowCloseAction.Exit) { exit(); return; }
        if (ClosePromptLayer.Visibility == Visibility.Visible) return;

        void Apply(WindowCloseAction choice)
        {
            CloseWindowPrompt();
            if (!SavePreferences(_preferences with { CloseAction = choice })) return;
            if (choice == WindowCloseAction.Background) Hide();
            else exit();
        }

        var choices = new UniformGrid { Columns = 2 };
        var background = Button("最小化到托盘", () => Apply(WindowCloseAction.Background), "close-background",
            background: "Action", foreground: "White");
        background.Margin = new Thickness(0, 0, 8, 0);
        choices.Children.Add(background);
        choices.Children.Add(Button("退出应用", () => Apply(WindowCloseAction.Exit), "close-exit"));
        var dismiss = Button("取消", CloseWindowPrompt, "close-cancel", Glyph.Close);
        var card = DialogCard("以后关闭窗口时", choices, dismiss);
        _closePromptFocus = Keyboard.FocusedElement;
        ClosePromptLayer.Children.Add(card);
        ClosePromptLayer.Visibility = Visibility.Visible;
        UpdateDialogBackdrop();
        background.Focus();
        AnimateDialog(card);
    }

    private void CloseWindowPrompt()
    {
        ClosePromptLayer.Visibility = Visibility.Collapsed;
        ClosePromptLayer.Children.Clear();
        UpdateDialogBackdrop();
        _closePromptFocus?.Focus();
        _closePromptFocus = null;
        Dispatcher.InvokeAsync(OfferFilePrompt);
    }

    private void RenderWindowSettings()
    {
        Section("关闭窗口时", 24);
        var options = new[] { ("询问", WindowCloseAction.Ask), ("最小化到托盘", WindowCloseAction.Background), ("退出应用", WindowCloseAction.Exit) };
        Body.Children.Add(ChoiceCard(options.Select(item => (item.Item1, item.Item2 == _preferences.CloseAction,
            (Action)(() => SavePreferences(_preferences with { CloseAction = item.Item2 })))).ToArray(), "close-action"));

        Section("Windows 集成", 24);
        var panel = new StackPanel();
        panel.Children.Add(WindowsOption("登录 Windows 时启动", "windows-startup", WindowsStartup.IsEnabled, WindowsStartup.SetEnabled));
        panel.Children.Add(WindowsOption("加入资源管理器「发送到」", "windows-send-to", ExplorerShortcut.IsEnabled, ExplorerShortcut.SetEnabled));
        Body.Children.Add(Card(panel, 8));
    }

    private ToggleButton WindowsOption(string label, string id, Func<bool> read, Action<bool> write)
    {
        var toggle = new ToggleButton
        {
            Content = Label(label, 14), Style = (Style)FindResource("OrbSwitch"),
            Margin = new Thickness(4),
        };
        AutomationProperties.SetName(toggle, label);
        AutomationProperties.SetAutomationId(toggle, id);
        try { toggle.IsChecked = read(); }
        catch (Exception error) when (IntegrationError(error))
        {
            toggle.IsEnabled = false;
            toggle.ToolTip = "Windows 设置不可用";
        }
        toggle.Click += (_, _) =>
        {
            try { write(toggle.IsChecked == true); }
            catch (Exception error) when (IntegrationError(error))
            {
                toggle.IsChecked = toggle.IsChecked != true;
                ShowMessage("无法更新设置", "请检查 Windows 权限或已有的 LocalBridge 启动项和快捷方式。");
            }
        };
        return toggle;
    }

    private static bool IntegrationError(Exception error) => error is IOException or UnauthorizedAccessException
        or System.Security.SecurityException or COMException;
}
