using System.Runtime.InteropServices;
using System.Text;
using LocalBridge.Windows.Connection;
using static LocalBridge.Windows.WindowsClipboardNative;

namespace LocalBridge.Windows;

internal sealed class VerificationCodeClipboard(nint owner)
{
    internal const string ExclusionFormat = "ExcludeClipboardContentFromMonitorProcessing";

    public uint Write(string code)
    {
        if (owner == 0 || !VerificationCode.IsValid(code)) return 0;
        var exclusion = RegisterClipboardFormat(ExclusionFormat);
        if (exclusion == 0) return 0;

        var payload = Encoding.Unicode.GetBytes(code + '\0');
        var text = Allocate(payload);
        Array.Clear(payload);
        var excluded = Allocate([0]);
        try
        {
            if (text == 0 || excluded == 0 || !OpenClipboard(owner)) return 0;
            try
            {
                if (!EmptyClipboard()) return 0;
                if (SetClipboardData(exclusion, excluded) != 0)
                {
                    excluded = 0;
                    if (SetClipboardData(UnicodeText, text) != 0)
                    {
                        text = 0;
                        var sequence = GetClipboardSequenceNumber();
                        if (sequence != 0) return sequence;
                    }
                }
                EmptyClipboard();
                return 0;
            }
            finally { CloseClipboard(); }
        }
        finally
        {
            if (text != 0) GlobalFree(text);
            if (excluded != 0) GlobalFree(excluded);
        }
    }

    // OpenClipboard holds the same lock while checking ownership and clearing. A later
    // write of identical digits, a file drop or delayed data must keep its own contents.
    public bool ClearIfOwned(uint sequence)
    {
        if (sequence == 0) return true;
        if (!OpenClipboard(owner)) return false;
        try
        {
            return GetClipboardOwner() != owner || GetClipboardSequenceNumber() != sequence || EmptyClipboard();
        }
        finally { CloseClipboard(); }
    }

    [DllImport("user32.dll")] private static extern nint GetClipboardOwner();
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
}
