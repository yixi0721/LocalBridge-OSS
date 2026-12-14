using System.IO;
using System.Runtime.InteropServices;

namespace LocalBridge.Windows;

internal static class ExplorerShortcut
{
    private static string ShortcutPath()
    {
        var directory = Environment.GetFolderPath(Environment.SpecialFolder.SendTo);
        if (!Directory.Exists(directory)) throw new DirectoryNotFoundException();
        return Path.Combine(directory, "LocalBridge.lnk");
    }

    public static bool IsEnabled()
    {
        var path = ShortcutPath();
        return File.Exists(path) && InspectOrCreate(path, create: false);
    }

    public static void SetEnabled(bool enabled)
    {
        var path = ShortcutPath();
        if (enabled) InspectOrCreate(path, create: true);
        else if (File.Exists(path) && InspectOrCreate(path, create: false)) File.Delete(path);
    }

    private static bool InspectOrCreate(string path, bool create)
    {
        var target = Environment.ProcessPath;
        if (target is null || !string.Equals(Path.GetFileName(target), "LocalBridge.Windows.exe", StringComparison.OrdinalIgnoreCase))
            throw new IOException("LocalBridge app host is unavailable.");
        var shellType = Type.GetTypeFromProgID("WScript.Shell") ?? throw new IOException("Windows Script Host is unavailable.");
        dynamic shell = Activator.CreateInstance(shellType)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(path);
            try
            {
                string previous = shortcut.TargetPath;
                if (File.Exists(path) && (shortcut.Arguments != "--send" ||
                    !string.Equals(Path.GetFileName(previous), Path.GetFileName(target), StringComparison.OrdinalIgnoreCase)))
                    throw new IOException("The Send To shortcut belongs to another application.");
                if (!create) return string.Equals(previous, target, StringComparison.OrdinalIgnoreCase);
                shortcut.TargetPath = target;
                shortcut.Arguments = "--send";
                shortcut.WorkingDirectory = Path.GetDirectoryName(target);
                shortcut.IconLocation = target + ",0";
                shortcut.Save();
                return true;
            }
            finally { Marshal.ReleaseComObject(shortcut); }
        }
        finally { Marshal.ReleaseComObject(shell); }
    }
}
