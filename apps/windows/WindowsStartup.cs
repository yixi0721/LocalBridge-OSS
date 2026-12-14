using System.IO;
using Microsoft.Win32;

namespace LocalBridge.Windows;

internal static class WindowsStartup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LocalBridge";

    public static bool IsEnabled()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        return run?.GetValue(ValueName) is string value && string.Equals(value, Command(), StringComparison.OrdinalIgnoreCase);
    }

    public static void SetEnabled(bool enabled)
    {
        var command = Command() ?? throw new IOException("LocalBridge app host is unavailable.");
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        var previous = run.GetValue(ValueName);
        if (previous is not null && (previous is not string value ||
            !value.EndsWith(@"\LocalBridge.Windows.exe"" --background", StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The startup entry belongs to another application.");
        if (enabled) run.SetValue(ValueName, command, RegistryValueKind.String);
        else if (string.Equals(previous as string, command, StringComparison.OrdinalIgnoreCase))
            run.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    private static string? Command() => Environment.ProcessPath is { } path &&
        string.Equals(Path.GetFileName(path), "LocalBridge.Windows.exe", StringComparison.OrdinalIgnoreCase)
        ? $"\"{path}\" --background" : null;
}
