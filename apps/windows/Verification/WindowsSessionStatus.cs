using System.Runtime.InteropServices;

namespace LocalBridge.Windows;

internal sealed class WindowsSessionStatus : IDisposable
{
    internal const int ChangeMessage = 0x02B1;
    private readonly nint _window;
    private bool _registered;

    public bool Unlocked { get; private set; }

    public WindowsSessionStatus(nint window)
    {
        _window = window;
        _registered = WTSRegisterSessionNotification(window, 0); // NOTIFY_FOR_THIS_SESSION
        Unlocked = _registered && QueryUnlocked();
    }

    public bool Update(int message, nint reason)
    {
        if (!_registered || message != ChangeMessage) return false;
        var unlocked = (int)reason switch
        {
            2 or 4 or 6 or 7 => false, // console disconnect, remote disconnect, logoff, lock
            8 => true, // unlock
            1 or 3 or 5 => QueryUnlocked(), // console connect, remote connect, logon
            _ => Unlocked,
        };
        if (unlocked == Unlocked) return false;
        Unlocked = unlocked;
        return true;
    }

    // WTSSessionInfoEx returns WTSINFOEXW. Its 64-bit-aligned Level 1 data begins
    // at offset 8, with SessionState at 12 and SessionFlags at 16. No names are read.
    internal static bool QueryUnlocked()
    {
        if (!WTSQuerySessionInformation(0, -1, 25, out var data, out var size)) return false;
        try
        {
            return size >= 20 && Marshal.ReadInt32(data) == 1 &&
                Marshal.ReadInt32(data, 12) == 0 && Marshal.ReadInt32(data, 16) == 1;
        }
        finally { WTSFreeMemory(data); }
    }

    public void Dispose()
    {
        if (!_registered) return;
        WTSUnRegisterSessionNotification(_window);
        _registered = false;
        Unlocked = false;
    }

    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(nint window, uint flags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(nint window);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformation(nint server, int session, int kind, out nint buffer, out int size);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint buffer);
}
