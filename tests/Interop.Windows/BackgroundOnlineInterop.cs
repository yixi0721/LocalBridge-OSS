using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using LocalBridge.Windows.Connection;

internal static class BackgroundOnlineInterop
{
    public static async Task RunAsync(string directory)
    {
        var identity = "LocalBridge Background QA " + Guid.NewGuid().ToString("N");
        var data = Directory.CreateDirectory(directory).FullName;
        using var log = new TextWriterTraceListener(Path.Combine(data, "connection-trace.log"));
        LanBridge.ConnectionTrace.Listeners.Add(log);
        LanBridge.ConnectionTrace.Switch.Level = SourceLevels.Verbose;
        Trace.AutoFlush = true;
        try
        {
            var received = Directory.CreateDirectory(System.IO.Path.Combine(data, "received")).FullName;
            var textReceipts = 0;
            await using var bridge = new LanBridge(data, identity, "后台测试电脑", IPAddress.Loopback, discoveryPort: 0,
                receiveTarget: _ => new ReceiveTarget(received, false),
                textReceived: value =>
                {
                    if (value == "LocalBridge background QA from Android") Interlocked.Increment(ref textReceipts);
                });
            using var relay = new Relay(bridge.Port);
            var sessions = 0;
            var lastOnline = 0;
            var codeReceipts = 0;
            Guid? file = null;
            Guid? text = null;
            bridge.VerificationCodeReceived += _ => Interlocked.Increment(ref codeReceipts);
            bridge.Changed += () =>
            {
                var snapshot = bridge.Snapshot;
                if (snapshot.Prompt is { } prompt) bridge.RespondToPairing(prompt.RequestId, true);
                var online = snapshot.Devices.Any(peer => peer.Online) ? 1 : 0;
                if (Interlocked.Exchange(ref lastOnline, online) == 0 && online == 1) Interlocked.Increment(ref sessions);
            };
            bridge.SetPairingOpen(true);
            Console.WriteLine($"READY {relay.Port} {bridge.Id}");
            while (await Console.In.ReadLineAsync() is { } command)
            {
                var peer = bridge.Snapshot.Devices.SingleOrDefault();
                switch (command)
                {
                    case "STATUS":
                        var filePhase = bridge.Files.Snapshot.FirstOrDefault(item => item.Id == file)?.Phase;
                        var textPhase = bridge.Texts.Snapshot.FirstOrDefault(item => item.Id == text)?.Phase;
                        Console.WriteLine($"STATUS online={peer?.Online == true} text={peer?.TextReady == true} " +
                            $"sessions={Volatile.Read(ref sessions)} codes={Volatile.Read(ref codeReceipts)} " +
                            $"refused={relay.Refused} filePhase={filePhase} textPhase={textPhase}");
                        break;
                    case "VERIFY_INCOMING":
                        var receivedFile = Path.Combine(received, "android-background.bin");
                        var complete = bridge.Files.Snapshot.Any(item => item.Incoming && item.Phase == TransferPhase.Completed);
                        var matches = complete && File.Exists(receivedFile) &&
                            (await File.ReadAllBytesAsync(receivedFile)).AsSpan().SequenceEqual(
                                Enumerable.Range(0, 48 * 1024).Select(index => unchecked((byte)(index * 31))).ToArray());
                        Console.WriteLine($"INCOMING text={Volatile.Read(ref textReceipts) == 1} file={matches}");
                        break;
                    case "SEND" when peer is { Online: true, TextReady: true }:
                        var path = Path.Combine(data, "background-" + Guid.NewGuid().ToString("N") + ".bin");
                        var contents = RandomNumberGenerator.GetBytes(64 * 1024);
                        await File.WriteAllBytesAsync(path, contents);
                        file = bridge.SendFiles(peer.Id, [path]);
                        text = bridge.SendText(peer.Id, "LocalBridge background QA synthetic text");
                        Console.WriteLine(file != null && text != null
                            ? $"QUEUED {Path.GetFileName(path)} {Convert.ToHexString(SHA256.HashData(contents))}" : "SEND_FAILED");
                        break;
                    case "SEND_TEXT" when peer is { Online: true, TextReady: true }:
                        text = bridge.SendText(peer.Id, "LocalBridge background QA late frame");
                        Console.WriteLine(text != null ? "TEXT_QUEUED" : "SEND_FAILED");
                        break;
                    case "ALLOW_CODES" when peer is { Online: true }:
                        Console.WriteLine(bridge.SetPermissions(peer.Id, peer.Permissions with { Codes = true })
                            ? "CODES_ALLOWED" : "CODES_FAILED");
                        break;
                    case "ALLOW_INCOMING" when peer is { Online: true }:
                        Console.WriteLine(bridge.SetPermissions(peer.Id, peer.Permissions with { AutoReceive = true })
                            ? "INCOMING_ALLOWED" : "INCOMING_FAILED");
                        break;
                    case "PAUSE":
                        relay.SetPath(Relay.Path.Closed);
                        Console.WriteLine("PAUSED");
                        break;
                    case "SILENCE_PHONE":
                        relay.SetPath(Relay.Path.DropPhoneTraffic);
                        Console.WriteLine("PHONE_TRAFFIC_DROPPED");
                        break;
                    case "RESUME":
                        relay.SetPath(Relay.Path.Open);
                        Console.WriteLine("RESUMED");
                        break;
                    case "STOP": return;
                    default: Console.WriteLine("UNAVAILABLE"); break;
                }
            }
        }
        finally
        {
            LanBridge.ConnectionTrace.Listeners.Remove(log);
            if (CngKey.Exists(identity))
            {
                using var key = CngKey.Open(identity);
                key.Delete();
            }
        }
    }

    private sealed class Relay : IDisposable
    {
        public enum Path { Open, Closed, DropPhoneTraffic }

        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<TcpClient, byte> clients = new();
        private readonly CancellationTokenSource stopping = new();
        private readonly Task accept;
        private volatile Path path;
        private int refused;

        public Relay(int destinationPort)
        {
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            accept = AcceptAsync(destinationPort, stopping.Token);
        }

        public int Port { get; }
        public int Refused => Volatile.Read(ref refused);

        public void SetPath(Path value)
        {
            path = value;
            if (value == Path.Closed) foreach (var client in clients.Keys) client.Dispose();
        }

        private async Task AcceptAsync(int port, CancellationToken cancellation)
        {
            try
            {
                while (!cancellation.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(cancellation);
                    clients.TryAdd(client, 0);
                    _ = ForwardAsync(client, port, cancellation);
                }
            }
            catch (OperationCanceledException) { }
        }

        private async Task ForwardAsync(TcpClient client, int port, CancellationToken cancellation)
        {
            using (client)
            using (var target = new TcpClient())
            {
                try
                {
                    if (path != Path.Open) { Interlocked.Increment(ref refused); return; }
                    await target.ConnectAsync(IPAddress.Loopback, port, cancellation);
                    var downstream = client.GetStream();
                    var upstream = target.GetStream();
                    var phoneToComputer = ForwardPhoneAsync(downstream, upstream, cancellation);
                    var computerToPhone = upstream.CopyToAsync(downstream, cancellation);
                    var ended = await Task.WhenAny(phoneToComputer, computerToPhone);
                    await ended;
                    // Simulate a radio path failure that does not deliver TCP FIN to Android.
                    if (ended == computerToPhone && path == Path.DropPhoneTraffic) await phoneToComputer;
                }
                catch (Exception error) when (error is IOException or SocketException or ObjectDisposedException or OperationCanceledException) { }
                finally { clients.TryRemove(client, out _); }
            }
        }

        private async Task ForwardPhoneAsync(Stream phone, Stream computer, CancellationToken cancellation)
        {
            var bytes = new byte[16 * 1024];
            while (true)
            {
                var read = await phone.ReadAsync(bytes, cancellation);
                if (read == 0) return;
                if (path == Path.Open)
                    await computer.WriteAsync(bytes.AsMemory(0, read), cancellation);
            }
        }

        public void Dispose()
        {
            stopping.Cancel();
            accept.GetAwaiter().GetResult();
            listener.Stop();
            SetPath(Path.Closed);
            stopping.Dispose();
        }
    }
}
