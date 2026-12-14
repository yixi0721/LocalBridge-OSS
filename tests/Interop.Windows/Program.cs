using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using LocalBridge.Windows;
using LocalBridge.Windows.Connection;

if (args is ["windows-compatibility"])
{
    await WindowsCompatibilityInterop.VerifyAsync();
    return;
}

if (args is ["installed-peer"])
{
    await WindowsCompatibilityInterop.RunInstalledPeerAsync();
    return;
}

if (args is ["hotspot-discovery"])
{
    await HotspotDiscovery.VerifyAsync();
    return;
}

if (args is ["activation"])
{
    await WindowsCompatibilityInterop.VerifyActivationAsync();
    return;
}

if (args is ["file-link-reconnect"])
{
    await FileInterop.VerifyReconnectAsync();
    return;
}

if (args is ["background-online", var backgroundDirectory])
{
    await BackgroundOnlineInterop.RunAsync(backgroundDirectory);
    return;
}

if (args is ["companion-offers"] or ["companion-failures"])
{
    await CompanionInterop.VerifyOffersAsync(failuresOnly: args[0] == "companion-failures");
    return;
}

if (args is [var companionAddress, "companion"])
{
    await CompanionInterop.ServeAndroidAsync(IPAddress.Parse(companionAddress));
    return;
}

if (args is ["text-received"])
{
    await TextInterop.VerifyReceivedAsync();
    return;
}

if (args is ["code-privacy" or "code-privacy-native"])
{
    try
    {
        var nativeClipboard = args[0] == "code-privacy-native";
        CodePrivacy.Verify(nativeClipboard);
        var clipboard = nativeClipboard ? "PRIVATE_NATIVE_CLIPBOARD" : "SIMULATED_CLIPBOARD";
        Console.WriteLine($"WINDOWS {clipboard}_TIMERS_OWNERSHIP_LOCK_FULLSCREEN_PRIVACY PASS");
    }
    catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
    {
        Console.Error.WriteLine($"WINDOWS CODE_PRIVACY FAIL ({error.Message})");
        Environment.ExitCode = 1;
    }
    return;
}

if (args.Length > 1 && args[1] == "codes")
{
    await CodeInterop.RunAsync(IPAddress.Parse(args[0]));
    return;
}

if (args.Length > 1 && args[1] is "files" or "history" or "system")
{
    await FileInterop.RunAsync(IPAddress.Parse(args[0]), args[1] == "history", args[1] == "system");
    return;
}

const string phoneA = "Interop Android A";
const string renamed = "Interop A Renamed";
const string phoneB = "Interop Android B";
const string windowsReject = "Interop Windows Reject";
const string androidReject = "Interop Android Reject";
Trace.Listeners.Add(new TextWriterTraceListener(Console.Error));
var run = Guid.NewGuid().ToString("N");
var key = "LocalBridge Interop " + run;
var directory = Path.Combine(Path.GetTempPath(), "LocalBridge-Interop-" + run);
try
{
    var testAddress = args.Length == 0 ? IPAddress.Any : IPAddress.Parse(args[0]);
    await using var bridge = new LanBridge(directory, key, "Interop Windows", testAddress, discoveryPort: 0);
    bridge.SetPairingOpen(true);
    Console.WriteLine($"READY {bridge.Port} {bridge.DiscoveryPort} {bridge.Id}");
    Console.Out.Flush();
    var prompts = new HashSet<Guid>();
    var checkedNames = new HashSet<string>();
    string? idA = null;
    string? idB = null;
    var invited = false;
    var changedPermissions = false;
    var sawOffline = false;
    var revokedA = false;
    long? revokeAfter = null;
    var end = Environment.TickCount64 + 115_000;
    var abort = Task.Run(Console.ReadLine);
    while (Environment.TickCount64 < end)
    {
        if (abort.IsCompletedSuccessfully && abort.Result == "STOP") return;
        var state = bridge.Snapshot;
        if (state.Prompt is { } prompt && prompts.Add(prompt.RequestId))
        {
            if (prompt.Name is not (phoneA or phoneB or windowsReject or androidReject))
                throw new InvalidOperationException("Unexpected test peer");
            checkedNames.Add(prompt.Name);
            Check(bridge.RespondToPairing(prompt.RequestId, prompt.Name != windowsReject), "Windows decision");
        }

        if (!invited && state.Nearby.FirstOrDefault(device => device.Name == phoneB) is { } nearby)
            invited = bridge.Invite(nearby.Id);

        var a = state.Devices.FirstOrDefault(device => device.Name is phoneA or renamed);
        var b = state.Devices.FirstOrDefault(device => device.Name == phoneB);
        if (!changedPermissions && a is { Online: true } && b is { Online: true })
        {
            Check(a.Permissions == DevicePermissions.Initial && b.Permissions == DevicePermissions.Initial, "Windows default permissions");
            idA = a.Id;
            idB = b.Id;
            Check(bridge.SetPermissions(a.Id, a.Permissions with { AutoReceive = true }) && bridge.Rename(a.Id, renamed), "Windows device settings");
            var updated = bridge.Snapshot.Devices;
            Check(updated.Single(device => device.Id == idA) is { Name: renamed, Permissions.AutoReceive: true } &&
                updated.Single(device => device.Id == idB).Permissions == DevicePermissions.Initial, "Windows independent permissions");
            changedPermissions = true;
            Console.WriteLine("WINDOWS TWO_PEERS_AND_PERMISSIONS PASS");
        }
        if (changedPermissions && a is { Online: false }) sawOffline = true;
        if (sawOffline && a is { Online: true }) revokeAfter ??= Environment.TickCount64 + 4_500;
        if (!revokedA && revokeAfter is { } due && due <= Environment.TickCount64)
        {
            Check(a is { Online: true } && a.Id == idA && a.Permissions.AutoReceive, "Windows reconnect kept permissions");
            await bridge.UnpairAsync(idA!);
            revokedA = true;
            Console.WriteLine("WINDOWS RECONNECT_AND_REVOKE PASS");
        }
        if (revokedA && state.Devices.Length == 0)
        {
            Check(invited && checkedNames.SetEquals([phoneA, phoneB, windowsReject, androidReject]), "Windows discovery, approval and refusal");
            await Task.Delay(1_000);
            Console.WriteLine("WINDOWS PASS");
            return;
        }
        await Task.Delay(35);
    }
    throw new TimeoutException("Interop scenarios did not finish");
}
finally
{
    if (CngKey.Exists(key))
    {
        using var cng = CngKey.Open(key);
        cng.Delete();
    }
    if (Directory.Exists(directory))
    {
        foreach (var name in new[] { "identity.cer", "devices.json", "instance.lock" }) File.Delete(Path.Combine(directory, name));
        Directory.Delete(directory);
    }
}

static void Check(bool passed, string scenario)
{
    if (!passed) throw new InvalidOperationException(scenario);
}
