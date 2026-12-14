using System.Runtime.InteropServices;

namespace LocalBridge.Windows;

internal sealed class VerificationCodeNotification(nint window) : IDisposable
{
    private const int CallbackMessage = 0x802C; // WM_APP + 44
    private const int BalloonClicked = 0x0405; // NIN_BALLOONUSERCLICK
    private uint _nextId;
    private uint _activeId;

    public event Action? Clicked;

    public void Show()
    {
        Dismiss();
        var data = Data(++_nextId);
        data.Flags = 0x0001 | 0x0002 | 0x0004; // NIF_MESSAGE | NIF_ICON | NIF_TIP
        data.Callback = CallbackMessage;
        data.Icon = LoadIcon(0, 32512); // IDI_APPLICATION
        data.Tip = "LocalBridge";
        if (!Shell_NotifyIcon(0, ref data)) return; // NIM_ADD
        _activeId = data.Id;
        data.Flags = 0x0010 | 0x0040; // NIF_INFO | NIF_REALTIME
        data.Text = "有新验证码";
        data.Title = "LocalBridge";
        data.InfoFlags = 0x0010 | 0x0080; // NIIF_NOSOUND | NIIF_RESPECT_QUIET_TIME
        if (!Shell_NotifyIcon(1, ref data)) Dismiss(); // NIM_MODIFY
    }

    public bool HandleMessage(int message, nint id, nint reason)
    {
        if (message != CallbackMessage || _activeId == 0 || (uint)id != _activeId || reason != BalloonClicked) return false;
        Dismiss();
        Clicked?.Invoke();
        return true;
    }

    public void Dismiss()
    {
        if (_activeId == 0) return;
        var data = Data(_activeId);
        Shell_NotifyIcon(2, ref data); // NIM_DELETE
        _activeId = 0;
    }

    public void Dispose() => Dismiss();

    private NotificationData Data(uint id) => new()
    {
        Size = (uint)Marshal.SizeOf<NotificationData>(), Window = window, Id = id,
        Tip = "", Text = "", Title = "",
    };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotificationData
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public uint Flags;
        public int Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Text;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Title;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW")]
    private static extern bool Shell_NotifyIcon(uint command, ref NotificationData data);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")]
    private static extern nint LoadIcon(nint module, nint name);
}
