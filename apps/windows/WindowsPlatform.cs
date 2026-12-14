using System;

namespace LocalBridge.Windows;

internal static class WindowsPlatform
{
    public static bool IsWindows11 => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000);
}
