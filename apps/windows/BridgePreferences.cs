using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace LocalBridge.Windows;

internal enum WindowCloseAction { Ask, Background, Exit }

internal sealed record OrbSettings
{
    public bool Enabled { get; init; }
    public int Diameter { get; init; } = 56;
    public int Opacity { get; init; } = 100;
    public bool Snap { get; init; } = true;
    public bool Fade { get; init; } = true;
    public bool HideInFullScreen { get; init; } = true;
    public bool ReduceMotion { get; init; }
    public int? X { get; init; }
    public int? Y { get; init; }
}

internal sealed record BridgePreferences
{
    public OrbSettings Orb { get; init; } = new();
    public int VerificationCodeDisplaySeconds { get; init; } = VerificationCodeInbox.DefaultDisplaySeconds;
    public bool VerificationCodePrivacy { get; init; }
    public AppearanceMode Theme { get; init; }
    public string? PhotoFolder { get; init; }
    public string? FileFolder { get; init; }
    public WindowCloseAction CloseAction { get; init; }

    private static string SettingsPath
    {
        get
        {
            var previewPath = Environment.GetEnvironmentVariable("LOCALBRIDGE_PREVIEW_SETTINGS");
            if (Environment.GetCommandLineArgs().Contains("--preview") &&
                previewPath is not null && Path.IsPathFullyQualified(previewPath))
                return previewPath;

            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LocalBridge", "settings.json");
        }
    }

    public static BridgePreferences Load()
    {
        try
        {
            return File.Exists(SettingsPath)
                ? JsonSerializer.Deserialize<BridgePreferences>(File.ReadAllText(SettingsPath)) ?? new()
                : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return new();
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsPath)!);
        var temporary = SettingsPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this));
            File.Move(temporary, SettingsPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public string? ConfiguredFolder(bool photos) => photos ? PhotoFolder : FileFolder;

    public string ReceiveFolder(bool photos) => ConfiguredFolder(photos) ?? Path.Combine(
        photos ? Environment.GetFolderPath(Environment.SpecialFolder.MyPictures) : Downloads(),
        "LocalBridge");

    private static string Downloads()
    {
        var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        try
        {
            var result = SHGetKnownFolderPath(in id, 0x4000, IntPtr.Zero, out var path);
            try
            {
                if (result == 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } downloads)
                    return downloads;
                Marshal.ThrowExceptionForHR(result);
                throw new IOException("无法定位系统下载目录。");
            }
            finally
            {
                Marshal.FreeCoTaskMem(path);
            }
        }
        catch (COMException exception)
        {
            throw new IOException("无法定位系统下载目录。", exception);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);
}
