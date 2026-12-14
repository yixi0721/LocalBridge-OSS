using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using static LocalBridge.Windows.WindowsClipboardNative;

namespace LocalBridge.Windows;

internal static class WindowsTextClipboard
{
    private const int AccessDenied = 5;
    private const int InvalidWindowHandle = 1400;

    internal static void Write(nint owner, string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (owner == 0) throw new Win32Exception(InvalidWindowHandle);
        var memory = Allocate(Encoding.Unicode.GetBytes(text + '\0'));
        if (memory == 0) throw new ExternalException("Unable to allocate clipboard text.");
        try
        {
            // Give a competing reader a short chance to release the clipboard before writing.
            var retries = 3;
            while (!OpenClipboard(owner))
            {
                var error = Marshal.GetLastWin32Error();
                if (error != AccessDenied || retries-- == 0) throw new Win32Exception(error);
                Thread.Sleep(10);
            }

            try
            {
                if (!EmptyClipboard() || SetClipboardData(UnicodeText, memory) == 0)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                memory = 0;
            }
            finally { CloseClipboard(); }
        }
        finally
        {
            if (memory != 0) GlobalFree(memory);
        }
    }
}

internal static class WindowsClipboardNative
{
    internal const uint UnicodeText = 13;

    internal static nint Allocate(byte[] bytes)
    {
        var handle = GlobalAlloc(0x0002, (nuint)bytes.Length); // GMEM_MOVEABLE
        if (handle == 0) return 0;
        var address = GlobalLock(handle);
        if (address == 0)
        {
            GlobalFree(handle);
            return 0;
        }
        Marshal.Copy(bytes, 0, address, bytes.Length);
        GlobalUnlock(handle);
        return handle;
    }

    [DllImport("user32.dll", SetLastError = true)] internal static extern bool OpenClipboard(nint window);
    [DllImport("user32.dll")] internal static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] internal static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] internal static extern nint SetClipboardData(uint format, nint data);
    [DllImport("kernel32.dll")] private static extern nint GlobalAlloc(uint flags, nuint size);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll")] internal static extern nint GlobalFree(nint memory);
}
