using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using LocalBridge.Windows.Connection;

internal static class CodeInterop
{
    private const string FirstCode = "82736491";
    private const string SecondCode = "93758421";
    private const string Phone = "Code Interop Android";

    public static async Task RunAsync(IPAddress address)
    {
        var directory = Directory.CreateTempSubdirectory("LocalBridge-CodeInterop-");
        var keyA = "LocalBridge Code Interop " + Guid.NewGuid().ToString("N");
        var keyB = "LocalBridge Code Interop " + Guid.NewGuid().ToString("N");
        var first = new ConcurrentQueue<string>();
        var second = new ConcurrentQueue<string>();
        LanBridge? a = null;
        LanBridge Start(string name, string key, ConcurrentQueue<string> received, int port = 0)
        {
            var bridge = new LanBridge(Path.Combine(directory.FullName, name), key, name, address, port);
            bridge.VerificationCodeReceived += code => received.Enqueue(code.Value);
            bridge.SetPairingOpen(true);
            return bridge;
        }

        try
        {
            a = Start("Interop PC A", keyA, first);
            await using var b = Start("Interop PC B", keyB, second);
            var discovery = a.DiscoveryPort;
            Console.WriteLine($"READY {a.Port} {discovery} {a.Id} {b.Port} {b.Id}");
            var prompts = new HashSet<Guid>();
            var commands = new HashSet<Guid>();
            var aObserved = false;
            var bObserved = false;
            var abort = Task.Run(Console.ReadLine);
            var deadline = Environment.TickCount64 + 90_000;

            while (Environment.TickCount64 < deadline)
            {
                if (abort.IsCompletedSuccessfully && abort.Result == "STOP") return;
                foreach (var bridge in new[] { a, b }.OfType<LanBridge>())
                {
                    var snapshot = bridge.Snapshot;
                    if (snapshot.Prompt is { } prompt && prompts.Add(prompt.RequestId))
                        Check(bridge.RespondToPairing(prompt.RequestId, prompt.Name == Phone), "Windows code pairing fixture");
                    foreach (var command in bridge.Texts.Snapshot.Where(text => text.Incoming && text.Text.StartsWith("code-test/")))
                    {
                        if (!commands.Add(command.Id)) continue;
                        var peer = snapshot.Devices.Single(item => item.Id == command.Peer);
                        switch (command.Text)
                        {
                            case "code-test/allow":
                            case "code-test/revoke":
                                var allow = command.Text == "code-test/allow";
                                Check(bridge.SetPermissions(peer.Id, peer.Permissions with { Codes = allow }), "Windows code permission");
                                break;
                            case "code-test/offline-a" when a is not null && bridge == b:
                                await a.DisposeAsync();
                                a = null;
                                break;
                            case "code-test/reconnect-a" when a is null && bridge == b:
                                a = Start("Interop PC A", keyA, first, discovery);
                                break;
                            case "code-test/done" when bridge == b:
                                Check(first.ToArray().SequenceEqual([FirstCode]) && second.ToArray().SequenceEqual([SecondCode]),
                                    "Only the designated authorized computer received each code");
                                Check(new[] { a, b }.OfType<LanBridge>().All(item => item.Files.History.Count == 0 &&
                                    item.Texts.Snapshot.All(text => text.Text != FirstCode && text.Text != SecondCode)),
                                    "Windows history excludes verification codes");
                                Check(Directory.EnumerateFiles(directory.FullName, "*.json", SearchOption.AllDirectories)
                                    .Select(File.ReadAllText).All(text => !text.Contains(FirstCode) && !text.Contains(SecondCode)),
                                    "Windows persistent files exclude verification codes");
                                Console.WriteLine("WINDOWS CODE_ROUTE_OFFLINE_REVOKE_AND_HISTORY PASS");
                                await Task.Delay(300);
                                Console.WriteLine("WINDOWS PASS");
                                return;
                        }
                    }
                }

                void Observe(LanBridge? bridge, ConcurrentQueue<string> received, ref bool observed)
                {
                    if (observed || received.IsEmpty || bridge?.Snapshot.Devices.FirstOrDefault(item => item.TextReady) is not { } peer)
                        return;
                    observed = bridge.SendText(peer.Id, "code-test/received") is not null;
                }

                Observe(a, first, ref aObserved);
                Observe(b, second, ref bObserved);
                await Task.Delay(35);
            }
            throw new TimeoutException("Verification code interoperability did not finish.");
        }
        finally
        {
            if (a is not null) await a.DisposeAsync();
            foreach (var name in new[] { keyA, keyB })
            {
                if (!CngKey.Exists(name)) continue;
                using var key = CngKey.Open(name);
                key.Delete();
            }
            directory.Delete(recursive: true);
        }
    }

    private static void Check(bool passed, string scenario)
    {
        if (!passed) throw new InvalidOperationException(scenario);
    }
}
