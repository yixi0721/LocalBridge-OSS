using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LocalBridge.Windows;
using LocalBridge.Windows.Connection;

internal static class WindowsCompatibilityInterop
{
    internal const string PeerName = "LocalBridge QA peer";
    private const string FromPeer = "LocalBridge compatibility fixture from peer";
    internal const string FromWindows = "LocalBridge compatibility fixture from Windows";
    private const string SyntheticCode = "91386427";
    private static readonly byte[] Picture = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9ZkAAAAASUVORK5CYII=");
    private static SslProtocols NativeProtocol => WindowsPlatform.IsWindows11 ? SslProtocols.Tls13 : SslProtocols.Tls12;

    public static async Task VerifyAsync()
    {
        var root = Directory.CreateTempSubdirectory("LocalBridge-WindowsInterop-");
        var pcKey = "LocalBridge QA PC " + Guid.NewGuid().ToString("N");
        var phoneKey = "LocalBridge QA phone " + Guid.NewGuid().ToString("N");
        var foreignKey = "LocalBridge QA other " + Guid.NewGuid().ToString("N");
        var received = root.CreateSubdirectory("received").FullName;
        var photos = root.CreateSubdirectory("photos").FullName;
        var pc = root.CreateSubdirectory("pc").FullName;
        var contents = RandomNumberGenerator.GetBytes(FileFrame.ChunkSize * 2 + 17);
        var hash = LanWire.Hex(SHA256.HashData(contents));
        var offer = new FileFrame(FileCommand.Offer, Guid.NewGuid(), FileManifest.Encode(
            [new(-1, "incoming.bin", contents.Length, hash)]));
        var codes = new ConcurrentQueue<VerificationCode>();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var stop = limit.Token;
        LanBridge Start(int discoveryPort = 0)
        {
            var bridge = new LanBridge(pc, pcKey, "Compatibility PC", IPAddress.Loopback, discoveryPort,
                receiveTarget: isPhoto => new ReceiveTarget(isPhoto ? photos : received, false));
            bridge.VerificationCodeReceived += codes.Enqueue;
            return bridge;
        }

        try
        {
            using var phone = new DeviceTrust(Path.Combine(root.FullName, "phone"), phoneKey);
            using var foreign = new DeviceTrust(Path.Combine(root.FullName, "foreign"), foreignKey);
            string association, identity;
            int oldPort, discoveryPort;
            await using (var bridge = Start())
            {
                identity = bridge.Id;
                oldPort = bridge.Port;
                discoveryPort = bridge.DiscoveryPort;
                bridge.SetPairingOpen(true);
                var target = await DiscoverAsync(discoveryPort, phone.Id, identity, stop);
                Check(target.Port == oldPort && target.Open == true, "Discovery advertised an unexpected listener.");
                using (var tls = await ConnectAsync(oldPort, identity, phone.Certificate, NativeProtocol, stop))
                {
                    association = await PairAsync(tls, identity, phone.Id, async digits =>
                    {
                        await WaitAsync(() => bridge.Snapshot.Prompt is not null, stop);
                        Check(bridge.Snapshot.Prompt is { Name: PeerName } prompt &&
                            prompt.Code == digits && bridge.RespondToPairing(prompt.RequestId, true), "Pairing comparison or approval failed.");
                    }, stop);
                    Check(await HeartbeatAsync(tls, stop) is { Allow: false, Value: TransferText.Capability },
                        "Verification codes must start disabled.");
                    await WaitAsync(() => bridge.Snapshot.Devices.Single() is { Online: true, TextReady: true }, stop);
                    Check(bridge.Snapshot.Devices.Single().Permissions == DevicePermissions.Initial, "Unexpected default permissions.");
                    Console.WriteLine($"WINDOWS BUILD {Environment.OSVersion.Version.Build} PAIRING MUTUAL_{tls.SslProtocol} PASS");

                    using (var other = await ConnectAsync(oldPort, identity, foreign.Certificate, NativeProtocol, stop))
                        Check((await ResumeAsync(other, association, stop)).T == "revoked", "A different certificate reused the pairing.");
                    await CheckUncertifiedClientAsync(oldPort, identity, association, stop);
                    Console.WriteLine("WINDOWS UNTRUSTED_AND_MISSING_CLIENT_CERTIFICATES REJECTED");

                    await SendTextAsync(tls, FromPeer, allowed: true, stop);
                    Check(bridge.Texts.Snapshot.Any(record => record.Incoming && record.Text == FromPeer), "Missing inbound text.");
                    var textId = bridge.SendText(phone.Id, FromWindows) ?? throw new InvalidOperationException("Cannot send outbound text.");
                    var text = await LanWire.ReadAsync(tls, stop);
                    Check(text is { T: "text", Value: FromWindows } && text.Id == textId.ToString("D"), "Incorrect outgoing text.");
                    await AcknowledgeTextAsync(tls, text, stop);
                    await WaitAsync(() => bridge.Texts.Snapshot.Any(record => record.Id == textId && record.Phase == TransferPhase.Completed), stop);
                    Console.WriteLine("WINDOWS TEXT_BIDIRECTIONAL PASS");

                    await WriteFileAsync(tls, offer, stop);
                    await ReadFileAsync(tls, offer.Id, FileCommand.Waiting, stop);
                    Check(!File.Exists(Path.Combine(received, "incoming.bin")) && bridge.Files.Approve(offer.Id, true),
                        "The initial file must await manual approval.");
                    var first = await ReadFileAsync(tls, offer.Id, FileCommand.Request, stop);
                    Check(first.Cursor == (0, 0), "Unexpected initial file offset.");
                    await SendChunkAsync(tls, first, contents, stop);
                    var partial = await ReadFileAsync(tls, offer.Id, FileCommand.Request, stop);
                    Check(partial.Cursor == (0, FileFrame.ChunkSize), "The first file chunk was not staged.");
                }
            }

            using var oldListener = new TcpListener(IPAddress.Loopback, oldPort);
            oldListener.Start();
            await using var restarted = Start(discoveryPort);
            var rediscovered = await DiscoverAsync(discoveryPort, phone.Id, identity, stop);
            Check(rediscovered.Port == restarted.Port && rediscovered.Port != oldPort, "Rediscovery did not refresh the TCP port.");
            using var resumed = await ConnectAsync(restarted.Port, identity, phone.Certificate, SslProtocols.Tls12, stop);
            Check((await ResumeAsync(resumed, association, stop)).T == "ready", "The original pairing did not resume.");
            Check((await HeartbeatAsync(resumed, stop)).Allow == false, "Initial code permission changed after restart.");
            await WriteFileAsync(resumed, offer, stop);
            var cursor = await ReadFileAsync(resumed, offer.Id, FileCommand.Request, stop);
            Check(cursor.Cursor == (0, FileFrame.ChunkSize), "The resumed file did not continue at the verified offset.");
            while (true)
            {
                await SendChunkAsync(resumed, cursor, contents, stop);
                cursor = await ReadFileAsync(resumed, offer.Id, null, stop);
                if (cursor.Command != FileCommand.Request) break;
            }
            Check(cursor.Command == FileCommand.Done && LanWire.Hex(SHA256.HashData(File.ReadAllBytes(Path.Combine(received, "incoming.bin")))) == hash,
                "The resumed inbound file did not match.");
            var outgoingPath = Path.Combine(root.FullName, "outgoing.bin");
            await File.WriteAllBytesAsync(outgoingPath, contents, stop);
            await VerifyOutboundBatchAsync(restarted, phone.Id, resumed, outgoingPath,
                [new(-1, "outgoing.bin", contents.Length, hash)], stop);
            Console.WriteLine($"WINDOWS DYNAMIC_PORT_RECONNECT {resumed.SslProtocol} FILE_RESUME_OFFSET_AND_BIDIRECTIONAL_SHA256 PASS");

            Check(restarted.SetPermissions(phone.Id, DevicePermissions.Initial with { AutoReceive = true }),
                "Cannot enable automatic receipt for the photo check.");
            await VerifyPicturesAsync(restarted, phone.Id, resumed, root.FullName, photos, received, stop);
            Console.WriteLine("WINDOWS BIDIRECTIONAL_PHOTO_AND_NESTED_FOLDER_PATHS_SHA256 PASS");

            var allowCodes = DevicePermissions.Initial with { Codes = true };
            await LanWire.WriteAsync(resumed, new("verificationCode") { Value = SyntheticCode }, stop);
            await HeartbeatAsync(resumed, stop);
            Check(codes.IsEmpty, "An unauthorized verification code was accepted.");
            Check(restarted.SetPermissions(phone.Id, allowCodes), "Cannot enable verification code permission.");
            Check((await HeartbeatAsync(resumed, stop)).Allow == true, "The peer did not receive code authorization.");
            await LanWire.WriteAsync(resumed, new("verificationCode") { Value = SyntheticCode }, stop);
            await HeartbeatAsync(resumed, stop);
            Check(codes.ToArray() is [{ Value: SyntheticCode } code] && code.PeerId == phone.Id, "The authorized code did not arrive.");
            Check(restarted.SetPermissions(phone.Id, allowCodes with { Codes = false, Text = false, Files = false }), "Cannot revoke permissions.");
            Check((await HeartbeatAsync(resumed, stop)).Allow == false, "The peer did not receive code revocation.");
            await LanWire.WriteAsync(resumed, new("verificationCode") { Value = SyntheticCode }, stop);
            await SendTextAsync(resumed, "Denied compatibility fixture", allowed: false, stop);
            var denied = offer with { Id = Guid.NewGuid() };
            await WriteFileAsync(resumed, denied, stop);
            await ReadFileAsync(resumed, denied.Id, FileCommand.Rejected, stop);
            Check(codes.Count == 1 && restarted.Texts.Snapshot.All(record => record.Text == FromPeer || record.Text == FromWindows) &&
                !Directory.EnumerateFiles(pc, "*.json", SearchOption.AllDirectories).Select(File.ReadAllText).Any(record => record.Contains(SyntheticCode)),
                "Denied text or verification code reached persistent records.");
            await restarted.UnpairAsync(phone.Id);
            Check((await LanWire.ReadAsync(resumed, stop)).T == "revoked", "The active session did not receive unpairing.");
            using var removed = await ConnectAsync(restarted.Port, identity, phone.Certificate, NativeProtocol, stop);
            Check((await ResumeAsync(removed, association, stop)).T == "revoked", "An unpaired device was able to reconnect.");
            Console.WriteLine("WINDOWS FILE_TEXT_CODE_PERMISSIONS UNPAIRING AND_CODE_HISTORY_EXCLUSION PASS");
        }
        finally { CleanUp(root, pcKey, phoneKey, foreignKey); }
    }

    public static async Task VerifyActivationAsync()
    {
        var scope = "Fixture." + Guid.NewGuid().ToString("N");
        using var primary = new WindowsActivation(scope);
        using var secondary = new WindowsActivation(scope);
        var fixture = new[] { Path.GetFullPath("fixture 有空格.txt"), Path.GetFullPath("fixture folder") };
        if (!primary.IsPrimary || secondary.IsPrimary ||
            !WindowsActivation.TryParse(["--send", ..fixture], out var paths, out var background) || background ||
            WindowsActivation.TryParse(["--send", "relative.txt"], out _, out _) ||
            !WindowsActivation.TryParse(["--background"], out _, out background) || !background)
            throw new InvalidOperationException("Windows launch argument or primary instance check failed.");
        primary.Listen(request => Task.FromResult(request.SequenceEqual(fixture)));
        Check(await secondary.ForwardAsync(paths) && !await secondary.ForwardAsync(["relative.txt"]),
            "Windows activation did not preserve the full batch and reject an invalid launch.");
        Console.WriteLine("WINDOWS SHELL_PATHS_AND_SINGLE_INSTANCE PASS");
    }

    public static Task RunInstalledPeerAsync() => RunInstalledPeerAsync(async (expected, stop) =>
    {
        Console.WriteLine("Enter the six digits shown by the isolated application for LocalBridge QA peer. Input is hidden.");
        var entered = await ReadComparisonDigitsAsync(stop);
        Check(entered == expected, "The installed application and fixture pairing numbers differ.");
        Console.WriteLine("Pairing comparison matched. Confirm in the isolated application.");
    }, _ =>
    {
        Console.WriteLine($"Send this text to {PeerName} in the isolated application: {FromWindows}");
        return Task.CompletedTask;
    });

    public static async Task RunInstalledPeerAsync(Func<string, CancellationToken, Task> compareAndApprove,
        Func<CancellationToken, Task> sendWindowsText)
    {
        var certificatePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LocalBridge", "Connection", "identity.cer");
        var identity = LanWire.Identity(File.ReadAllBytes(certificatePath));
        var root = Directory.CreateTempSubdirectory("LocalBridge-InstalledPeer-");
        var key = "LocalBridge installed QA peer " + Guid.NewGuid().ToString("N");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var stop = limit.Token;
        string? association = null;
        var port = 0;
        DeviceTrust? phone = null;
        try
        {
            phone = new DeviceTrust(root.FullName, key);
            var target = await DiscoverAsync(LanWire.DiscoveryPort, phone.Id, identity, stop);
            Check(target.Open == true, "Open Add Device in the isolated installed application before running this check.");
            port = target.Port!.Value;
            using var tls = await ConnectAsync(port, identity, phone.Certificate, NativeProtocol, stop);
            association = await PairAsync(tls, identity, phone.Id, async expected =>
            {
                using var comparison = CancellationTokenSource.CreateLinkedTokenSource(stop);
                comparison.CancelAfter(TimeSpan.FromSeconds(85));
                await compareAndApprove(expected, comparison.Token);
            }, stop);
            Check((await HeartbeatAsync(tls, stop)).Allow == false, "The new QA peer started with code permission enabled.");
            await SendTextAsync(tls, FromPeer, allowed: true, stop);
            Console.WriteLine($"INSTALLED WINDOWS MUTUAL_{tls.SslProtocol} PAIRING AND_INBOUND_TEXT PASS");
            using var sendLimit = CancellationTokenSource.CreateLinkedTokenSource(stop);
            sendLimit.CancelAfter(TimeSpan.FromSeconds(8));
            await sendWindowsText(sendLimit.Token);
            while (true)
            {
                await LanWire.WriteAsync(tls, Ping, stop);
                var message = await LanWire.ReadAsync(tls, stop);
                if (message.T == "pong")
                {
                    await Task.Delay(600, stop);
                    continue;
                }
                Check(message is { T: "text", Value: FromWindows }, "Unexpected installed application text.");
                await AcknowledgeTextAsync(tls, message, stop);
                Console.WriteLine("INSTALLED WINDOWS BIDIRECTIONAL_TEXT PASS");
                return;
            }
        }
        finally
        {
            try
            {
                if (phone is not null && association is not null)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    using var cleanup = await ConnectAsync(port, identity, phone.Certificate, NativeProtocol, deadline.Token);
                    await LanWire.WriteAsync(cleanup, new("forget") { Value = association }, deadline.Token);
                    Check((await LanWire.ReadAsync(cleanup, deadline.Token)).T == "revoked", "The installed fixture did not acknowledge unpairing.");
                    Console.WriteLine("INSTALLED WINDOWS TEMPORARY_PEER_REMOVED PASS");
                }
            }
            finally
            {
                phone?.Dispose();
                CleanUp(root, key);
            }
        }
    }

    private static async Task VerifyPicturesAsync(LanBridge bridge, string peer, SslStream tls,
        string root, string photos, string received, CancellationToken stop)
    {
        var hash = LanWire.Hex(SHA256.HashData(Picture));
        var picture = new TransferEntry(-1, "单张照片.png", Picture.Length, hash);
        var nested = new TransferEntry(1, "内嵌照片.png", Picture.Length, hash);
        TransferEntry[] folder = [new(-1, "项目文件夹", -1), new(0, "内部", -1), nested];
        await ReceivePictureAsync(tls, [picture], 0, stop);
        await ReceivePictureAsync(tls, folder, 2, stop);
        var single = Path.Combine(photos, picture.Name);
        var inside = Path.Combine(received, folder[0].Name, folder[1].Name, nested.Name);
        Check(LanWire.Hex(SHA256.HashData(File.ReadAllBytes(single))) == hash &&
            LanWire.Hex(SHA256.HashData(File.ReadAllBytes(inside))) == hash &&
            !File.Exists(Path.Combine(received, picture.Name)) && !Directory.Exists(Path.Combine(photos, folder[0].Name)),
            "The receiver misclassified the standalone photo or lost the nested photo path or bytes.");
        await VerifyOutboundBatchAsync(bridge, peer, tls, single, [picture], stop);
        await VerifyOutboundBatchAsync(bridge, peer, tls, Path.Combine(received, folder[0].Name), folder, stop);
    }

    private static async Task ReceivePictureAsync(SslStream tls, TransferEntry[] entries, int pictureIndex, CancellationToken stop)
    {
        var id = Guid.NewGuid();
        await WriteFileAsync(tls, new(FileCommand.Offer, id, FileManifest.Encode(entries)), stop);
        var request = await ReadFileAsync(tls, id, FileCommand.Request, stop);
        Check(request.Cursor == (pictureIndex, 0), "The receiver requested the wrong picture entry.");
        var data = FileFrame.WithCursor(FileCommand.Data, id, pictureIndex, 0, Picture.Length);
        Picture.CopyTo(data.Body.AsSpan(FileFrame.CursorSize));
        await WriteFileAsync(tls, data, stop);
        await ReadFileAsync(tls, id, FileCommand.Done, stop);
    }

    private static async Task VerifyOutboundBatchAsync(LanBridge bridge, string peer, SslStream tls, string path,
        TransferEntry[] expected, CancellationToken stop)
    {
        var id = bridge.SendFiles(peer, [path]) ?? throw new InvalidOperationException("Cannot send outbound batch.");
        var offer = await ReadFileAsync(tls, id, FileCommand.Offer, stop);
        Check(FileManifest.Decode(offer.Body).SequenceEqual(expected), "The outbound manifest did not preserve paths and hashes.");
        for (var index = 0; index < expected.Length; index++)
        {
            var entry = expected[index];
            if (entry.IsDirectory) continue;
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (long offset = 0; offset < entry.Size;)
            {
                await WriteFileAsync(tls, FileFrame.WithCursor(FileCommand.Request, id, index, offset), stop);
                var data = await ReadFileAsync(tls, id, FileCommand.Data, stop);
                Check(data.Cursor == (index, offset) && data.Body.Length - FileFrame.CursorSize <= entry.Size - offset,
                    "Unexpected outbound data position.");
                digest.AppendData(data.Body.AsSpan(FileFrame.CursorSize));
                offset += data.Body.Length - FileFrame.CursorSize;
            }
            Check(LanWire.Hex(digest.GetHashAndReset()) == entry.Hash, "Outbound file SHA-256 did not match.");
        }
        await WriteFileAsync(tls, new(FileCommand.Done, id), stop);
        await WaitAsync(() => bridge.Files.History.Any(record => record.Id == id && record.Phase == TransferPhase.Completed), stop);
    }

    private static async Task<string?> ReadComparisonDigitsAsync(CancellationToken stop)
    {
        if (Console.IsInputRedirected) return await Console.In.ReadLineAsync(stop);
        var digits = new char[6];
        var length = 0;
        while (true)
        {
            if (!Console.KeyAvailable)
            {
                await Task.Delay(50, stop);
                continue;
            }
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter && length == digits.Length) return new string(digits);
            if (key.Key == ConsoleKey.Backspace && length > 0) length--;
            if (key.KeyChar is >= '0' and <= '9' && length < digits.Length) digits[length++] = key.KeyChar;
        }
    }

    private static async Task<Packet> DiscoverAsync(int port, string peerId, string identity, CancellationToken stop)
    {
        using var udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var endpoint = new IPEndPoint(IPAddress.Loopback, port);
        await udp.SendAsync(LanWire.Encode(new("scan") { Id = peerId, Name = PeerName, Open = true }), endpoint, deadline.Token);
        var response = await udp.ReceiveAsync(deadline.Token);
        var device = LanWire.Decode(response.Buffer);
        Check(response.RemoteEndPoint.Equals(endpoint) &&
            device is { T: "device", Port: > 0 and <= 65535 } && device.Id == identity,
            "The loopback discovery response did not match the selected fixture.");
        return device;
    }

    private static async Task<SslStream> ConnectAsync(int port, string identity, X509Certificate2? phone,
        SslProtocols protocol, CancellationToken stop)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        SslStream? tls = null;
        try
        {
            await socket.ConnectAsync(IPAddress.Loopback, port, stop);
            tls = new SslStream(new NetworkStream(socket, ownsSocket: true), leaveInnerStreamOpen: false,
                (_, certificate, _, _) => certificate is not null && LanWire.Identity(certificate.GetRawCertData()) == identity);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "LocalBridge",
                ClientCertificates = phone is null ? [] : [phone],
                EnabledSslProtocols = protocol,
                AllowTlsResume = false
            }, stop);
            Check(tls.IsEncrypted && tls.SslProtocol == protocol && (phone is null || tls.IsMutuallyAuthenticated),
                "The connection did not use the required mutual TLS protocol.");
            return tls;
        }
        catch
        {
            tls?.Dispose();
            socket.Dispose();
            throw;
        }
    }

    private static async Task CheckUncertifiedClientAsync(int port, string identity, string association, CancellationToken stop)
    {
        try
        {
            using var tls = await ConnectAsync(port, identity, null, NativeProtocol, stop);
            Check((await ResumeAsync(tls, association, stop)).T != "ready", "A client without a certificate resumed a pairing.");
        }
        catch (Exception error) when (error is AuthenticationException or IOException) { }
    }

    private static async Task<string> PairAsync(SslStream tls, string pc, string peer, Func<string, Task> approve, CancellationToken stop)
    {
        await LanWire.WriteAsync(tls, new("pair") { Name = PeerName }, stop);
        var commitment = await LanWire.ReadAsync(tls, stop);
        Check(commitment.T == "commit" && LanWire.IsId(commitment.Value), "The server did not start the pairing commitment.");
        var nonce = RandomNumberGenerator.GetBytes(32);
        await LanWire.WriteAsync(tls, new("commit") { Value = LanWire.Hex(LanWire.PairHash("commit/client", pc, peer, nonce)) }, stop);
        var reveal = await LanWire.ReadAsync(tls, stop);
        Check(reveal.T == "reveal" && LanWire.IsId(reveal.Value), "The server did not reveal its pairing nonce.");
        var serverNonce = Convert.FromHexString(reveal.Value!);
        Check(CryptographicOperations.FixedTimeEquals(Convert.FromHexString(commitment.Value!),
            LanWire.PairHash("commit/server", pc, peer, serverNonce)), "The server commitment did not match.");
        await LanWire.WriteAsync(tls, new("reveal") { Value = LanWire.Hex(nonce) }, stop);
        var digits = BinaryPrimitives.ReadUInt32BigEndian(LanWire.PairHash("compare", pc, peer, serverNonce, nonce)) % 1_000_000;
        await approve(digits.ToString("D6", CultureInfo.InvariantCulture));
        await LanWire.WriteAsync(tls, new("decision") { Allow = true }, stop);
        Check(await LanWire.ReadAsync(tls, stop) is { T: "decision", Allow: true }, "Pairing was not approved.");
        await LanWire.WriteAsync(tls, new("save"), stop);
        Check((await LanWire.ReadAsync(tls, stop)).T == "ready", "The paired session was not accepted.");
        return LanWire.Hex(LanWire.PairHash("association", pc, peer, serverNonce, nonce));
    }

    private static async Task<Packet> ResumeAsync(SslStream tls, string association, CancellationToken stop)
    {
        await LanWire.WriteAsync(tls, new("resume") { Value = association }, stop);
        return await LanWire.ReadAsync(tls, stop);
    }

    private static Packet Ping { get; } = new("ping") { Value = "files", Name = TransferText.Capability, Open = true };

    private static async Task<Packet> HeartbeatAsync(SslStream tls, CancellationToken stop)
    {
        await LanWire.WriteAsync(tls, Ping, stop);
        var result = await LanWire.ReadAsync(tls, stop);
        Check(result.T == "pong", "A heartbeat did not receive its pong.");
        return result;
    }

    private static async Task SendTextAsync(SslStream tls, string message, bool allowed, CancellationToken stop)
    {
        var id = Guid.NewGuid().ToString("D");
        await LanWire.WriteAsync(tls, new("text") { Id = id, Value = message }, stop);
        var acknowledgment = await LanWire.ReadAsync(tls, stop);
        Check(acknowledgment.T == "textAck" && acknowledgment.Id == id && acknowledgment.Allow == allowed,
            "The text acknowledgement did not match the expected permission.");
    }

    private static Task AcknowledgeTextAsync(SslStream tls, Packet message, CancellationToken stop) =>
        LanWire.WriteAsync(tls, new("textAck") { Id = message.Id, Allow = true }, stop);

    private static ValueTask WriteFileAsync(SslStream tls, FileFrame frame, CancellationToken stop) =>
        tls.WriteAsync(frame.Encode().AsMemory(), stop);

    private static async Task<FileFrame> ReadFileAsync(SslStream tls, Guid id, FileCommand? expected, CancellationToken stop)
    {
        while (true)
        {
            var (_, frame) = await LanWire.ReadActiveAsync(tls, allowFiles: true, stop);
            Check(frame?.Id == id, "An unexpected file transfer frame arrived.");
            if (frame!.Command == FileCommand.Saving) continue;
            Check(expected is null || frame.Command == expected, $"Unexpected file transfer phase {frame.Command}.");
            return frame;
        }
    }

    private static ValueTask SendChunkAsync(SslStream tls, FileFrame request, byte[] contents, CancellationToken stop)
    {
        var (index, offset) = request.Cursor;
        Check(index == 0 && offset >= 0 && offset < contents.Length, "An invalid fixture file offset was requested.");
        var data = contents.AsSpan((int)offset, Math.Min(FileFrame.ChunkSize, contents.Length - (int)offset));
        var frame = FileFrame.WithCursor(FileCommand.Data, request.Id, 0, offset, data.Length);
        data.CopyTo(frame.Body.AsSpan(FileFrame.CursorSize));
        return WriteFileAsync(tls, frame, stop);
    }

    private static async Task WaitAsync(Func<bool> condition, CancellationToken stop)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stop);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        while (!condition()) await Task.Delay(25, deadline.Token);
    }

    private static void CleanUp(DirectoryInfo root, params string[] keys)
    {
        foreach (var name in keys.Where(CngKey.Exists))
        {
            using var key = CngKey.Open(name);
            key.Delete();
        }
        Check(string.Equals(root.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                StringComparison.OrdinalIgnoreCase) && (root.Attributes & FileAttributes.ReparsePoint) == 0,
            "The fixture directory did not resolve to the temporary directory.");
        root.Delete(recursive: true);
        Check(!Directory.Exists(root.FullName) && !keys.Any(CngKey.Exists), "Fixture identity or files remain.");
        Console.WriteLine("WINDOWS TEMPORARY_FIXTURE_IDENTITIES_AND_FILES_REMOVED PASS");
    }

    private static void Check(bool ok, string scenario)
    {
        if (!ok) throw new InvalidOperationException(scenario);
    }
}
