using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using LocalBridge.Windows;
using LocalBridge.Windows.Connection;

internal static class CodePrivacy
{
    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance(int seconds) => _ticks += TimeSpan.FromSeconds(seconds).Ticks;
    }

    public static void Verify(bool nativeClipboard)
    {
        var original = GetProcessWindowStation();
        var originalDesktop = GetThreadDesktop(GetCurrentThreadId());
        nint station = 0;
        nint desktop = 0;
        nint window = 0;
        try
        {
            if (nativeClipboard)
            {
                // Refuse to open an existing station. An isolated desktop alone shares the clipboard.
                const uint stationRights = 0x0002 | 0x0004 | 0x0008 | 0x0020;
                station = CreateWindowStation("LocalBridgeCodeTest-" + Guid.NewGuid().ToString("N"), 1, stationRights, 0);
                if (station == 0 && Marshal.GetLastWin32Error() == 5)
                    station = CreateWindowStation(null, 1, stationRights, 0); // CWF_CREATE_ONLY
                NativeCheck(station != 0, "Create private window station");
                var name = StationName(station);
                Check(!name.Equals("WinSta0", StringComparison.OrdinalIgnoreCase) && name != StationName(original),
                    "New station is separate from the user session clipboard");
                NativeCheck(SetProcessWindowStation(station), "Bind private window station");
                Check(StationName(GetProcessWindowStation()) == name, "Clipboard is confined to the test window station");
            }

            const uint desktopRights = 0x0001 | 0x0002 | 0x0080; // read objects, create window, write objects
            desktop = CreateDesktop("LocalBridgeCodeTest-" + Guid.NewGuid().ToString("N"), 0, 0, 0, desktopRights, 0);
            NativeCheck(desktop != 0 && SetThreadDesktop(desktop), "Bind private test desktop");
            window = CreateWindowEx(0, "STATIC", null, 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
            NativeCheck(window != 0, "Create hidden clipboard owner");
            VerifyInbox(window, new TestClipboard(nativeClipboard ? window : 0));
        }
        finally
        {
            if (window != 0) DestroyWindow(window);
            if (desktop != 0)
            {
                SetThreadDesktop(originalDesktop);
                CloseDesktop(desktop);
            }
            if (station != 0)
            {
                SetProcessWindowStation(original);
                CloseWindowStation(station);
            }
        }
    }

    private static string StationName(nint station)
    {
        var name = new StringBuilder(128);
        NativeCheck(GetUserObjectInformation(station, 2, name, name.Capacity * 2, out _), "Read window station name");
        return name.ToString();
    }

    private sealed class TestClipboard(nint nativeOwner)
    {
        private readonly VerificationCodeClipboard? _native = nativeOwner == 0 ? null : new(nativeOwner);
        private uint _sequence;
        private uint _format;

        public uint Write(string value) => _native?.Write(value) ?? Replace(13);

        public bool ClearIfOwned(uint sequence)
        {
            if (_native is not null) return _native.ClearIfOwned(sequence);
            if (sequence == _sequence) Replace(0);
            return true;
        }

        public bool HasText => _native is null ? _format == 13 : IsClipboardFormatAvailable(13);
        public bool HasFileDrop => _native is null ? _format == 15 : IsClipboardFormatAvailable(15);
        public bool HasHistoryExclusion => _native is null ||
            IsClipboardFormatAvailable(RegisterClipboardFormat(VerificationCodeClipboard.ExclusionFormat));

        public void LaterFileDrop()
        {
            if (_native is null) Replace(15);
            else PutFileDrop(nativeOwner);
        }

        private uint Replace(uint format)
        {
            _format = format;
            return ++_sequence;
        }
    }

    private static void VerifyInbox(nint window, TestClipboard clipboard)
    {
        var clock = new Clock();
        var allowed = true;
        var inbox = new VerificationCodeInbox((_, _) => allowed, clipboard.Write, clipboard.ClearIfOwned, clock);
        var code = new VerificationCode("synthetic-phone", "synthetic-pairing", "82736491");
        Check(!inbox.Receive(code, 30, false), "Initial session state is closed to codes");

        using var session = new WindowsSessionStatus(window);
        session.Update(WindowsSessionStatus.ChangeMessage, 8);
        Check(session.Unlocked, "Windows WTS session registration and unlock signal");
        inbox.SetUnlocked(session.Unlocked);
        Check(inbox.Receive(code, 30, false) && inbox.Display == code.Value && !clipboard.HasText,
            "Receiving never writes to the clipboard");
        clock.Advance(20);
        Check(inbox.Copy(false) && inbox.Display is null && clipboard.HasText && clipboard.HasHistoryExclusion,
            "Explicit code copy");
        clock.Advance(59);
        inbox.Refresh(false);
        Check(clipboard.HasText, "Display expiry does not clear the clipboard");
        clock.Advance(1);
        inbox.Refresh(false);
        Check(!clipboard.HasText && !inbox.HasWork, "Owned clipboard clears at 60 seconds after copying");

        Check(inbox.Receive(code, 15, false), "Custom display duration");
        clock.Advance(14);
        inbox.Refresh(false);
        Check(inbox.HasPending, "Display stays until configured expiry");
        clock.Advance(1);
        inbox.Refresh(false);
        Check(!inbox.HasPending && !inbox.Receive(code, 30, true), "Display expiry and full-screen suppression");
        Check(inbox.Receive(code, 30, false), "Display before entering full-screen");
        inbox.Refresh(true);
        Check(!inbox.HasPending, "Entering full-screen dismisses the visible code");

        inbox.PrivacyMode = true;
        Check(inbox.Receive(code, 30, false) && inbox.Display == "••••••" && inbox.Copy(false), "Privacy mode masks before explicit copy");
        var laterSameText = clipboard.Write(code.Value);
        Check(laterSameText != 0, "Write subsequent identical text");
        clock.Advance(60);
        inbox.Refresh(false);
        Check(clipboard.HasText && clipboard.ClearIfOwned(laterSameText), "Later identical text survives its predecessor's timer");

        Check(inbox.Receive(code, 30, false) && inbox.Copy(false) && inbox.Receive(code, 30, false), "Clipboard and display coexist");
        Check(session.Update(WindowsSessionStatus.ChangeMessage, 7) && !session.Unlocked, "Windows WTS lock signal");
        inbox.SetUnlocked(session.Unlocked);
        Check(!inbox.HasWork && !clipboard.HasText && !inbox.Receive(code, 30, false),
            "Lock clears the display and the owned clipboard immediately");

        session.Update(WindowsSessionStatus.ChangeMessage, 8);
        inbox.SetUnlocked(session.Unlocked);
        Check(inbox.Receive(code, 30, false) && inbox.Copy(false), "Copy before later file drop");
        clipboard.LaterFileDrop();
        session.Update(WindowsSessionStatus.ChangeMessage, 7);
        inbox.SetUnlocked(session.Unlocked);
        Check(clipboard.HasFileDrop && !inbox.HasWork, "Lock preserves a subsequent clipboard file list");

        inbox.SetUnlocked(true);
        Check(inbox.Receive(code, 30, false) && inbox.Copy(false) && inbox.Receive(code, 30, false), "Same peer before revocation");
        allowed = false;
        inbox.Refresh(false);
        Check(!inbox.HasWork && !clipboard.HasText, "Permission revocation clears the peer's temporary data");
    }

    private static void PutFileDrop(nint window)
    {
        var payload = Encoding.Unicode.GetBytes("C:\\LocalBridge-Synthetic\\file.txt\0\0");
        var bytes = new byte[20 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 20); // DROPFILES.pFiles
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(16), 1); // DROPFILES.fWide
        payload.CopyTo(bytes, 20);
        var handle = GlobalAlloc(2, (nuint)bytes.Length);
        NativeCheck(handle != 0, "Allocate synthetic clipboard file list");
        try
        {
            var data = GlobalLock(handle);
            NativeCheck(data != 0, "Lock synthetic file list memory");
            Marshal.Copy(bytes, 0, data, bytes.Length);
            GlobalUnlock(handle);
            NativeCheck(OpenClipboard(window), "Open isolated clipboard for file list");
            try
            {
                NativeCheck(EmptyClipboard() && SetClipboardData(15, handle) != 0, "Write synthetic clipboard file list");
                handle = 0;
            }
            finally { CloseClipboard(); }
        }
        finally { if (handle != 0) GlobalFree(handle); }
    }

    private static void Check(bool passed, string scenario)
    {
        if (!passed) throw new InvalidOperationException(scenario);
    }

    private static void NativeCheck(bool passed, string scenario)
    {
        if (!passed) throw new Win32Exception(Marshal.GetLastWin32Error(), scenario);
    }

    [DllImport("user32.dll")] private static extern nint GetProcessWindowStation();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowStation(string? name, uint flags, uint access, nint security);
    [DllImport("user32.dll")] private static extern bool CloseWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder name, int length, out int needed);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint thread);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint extended, string kind, string? title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
    [DllImport("user32.dll")] private static extern bool IsClipboardFormatAvailable(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")] private static extern nint GlobalFree(nint handle);
}
