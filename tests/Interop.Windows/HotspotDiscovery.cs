using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using LocalBridge.Windows.Connection;

internal static class HotspotDiscovery
{
    private static readonly TimeSpan ReceiveLimit = TimeSpan.FromSeconds(5);

    public static async Task VerifyAsync()
    {
        VerifyAddressSelection();
        var directory = Directory.CreateTempSubdirectory("LocalBridge-HotspotInterop-");
        var key = "LocalBridge Hotspot Interop " + Guid.NewGuid().ToString("N");
        var phoneKey = key + " Phone";
        using var hotspot = OpenUdp();
        using var phone = OpenUdp();
        using var legacy = OpenUdp();
        var probePort = ((IPEndPoint)hotspot.Client.LocalEndPoint!).Port;
        DiscoveryGateway[] Gateways() => [new(IPAddress.Loopback, NetworkInterface.LoopbackInterfaceIndex)];
        LanBridge Start() => new(directory.FullName, key, "Hotspot Test PC", IPAddress.Loopback,
            discoveryPort: 0, hotspotGateways: Gateways, hotspotProbePort: probePort);
        int oldPort;
        string server;
        try
        {
            var firstPhone = new string('a', 64);
            await using (var bridge = Start())
            {
                await CheckIdleAsync(hotspot);
                var legacyReply = await ScanAsync(legacy, bridge, new string('c', 64), expectingOpen: false);
                Check(legacyReply.Id == bridge.Id, "pre-existing scan while the PC is closed to pairing");

                bridge.SetPairingOpen(true);
                await CheckProbeAsync(hotspot, bridge);
                var response = await ScanAsync(phone, bridge, firstPhone, expectingOpen: true);
                Check(response.Id == bridge.Id && bridge.PairingUri?.StartsWith($"localbridge://pair/v1/{bridge.Port}/{bridge.Id}/") == true,
                    "discovery and the pairing QR advertise the same current listener and identity");
                Check(bridge.Snapshot.Nearby.Any(candidate => candidate.Id == firstPhone), "first-time phone appears in Nearby Devices");
                Check(bridge.Invite(firstPhone), "the discovered phone can be invited");
                var invite = await ReceiveAsync(phone, bridge.DiscoveryPort);
                Check(invite is { T: "invite", Open: true } && invite.Value == firstPhone, "invitation returns to the phone's scan socket");

                await CheckDiscoveryAfterClosedPortAsync(bridge, phone, firstPhone);
                oldPort = bridge.Port;
                server = bridge.Id;
            }

            using var clientIdentity = new DeviceTrust(Path.Combine(directory.FullName, "phone"), phoneKey);
            var association = LanWire.Hex(RandomNumberGenerator.GetBytes(32));
            using (var trust = new DeviceTrust(directory.FullName, key))
                trust.Put(new(clientIdentity.Id, "Hotspot Test Phone", association, DevicePermissions.Initial));

            using var oldListener = new TcpListener(IPAddress.Loopback, oldPort);
            oldListener.Start();
            while (hotspot.Available > 0) await ReceiveAsync(hotspot, null);
            await using var restarted = Start();
            Check(restarted.Port != oldPort && restarted.Id == server, "restart changed the TCP port and kept the identity");
            await CheckProbeAsync(hotspot, restarted);
            var reply = await ScanAsync(phone, restarted, clientIdentity.Id, expectingOpen: false);
            await ResumeAsync(restarted, reply, clientIdentity, association);
            Console.WriteLine("WINDOWS HOTSPOT_LOOPBACK_PROBE_SCAN_INVITE_DYNAMIC_PORT_MUTUAL_TLS PASS");
        }
        finally
        {
            foreach (var name in new[] { key, phoneKey }.Where(CngKey.Exists))
            {
                using var handle = CngKey.Open(name);
                handle.Delete();
            }
            if (directory.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) &&
                (directory.Attributes & FileAttributes.ReparsePoint) == 0)
                directory.Delete(recursive: true);
        }
    }

    private static void VerifyAddressSelection()
    {
        var wifi = new LanAddresses.Link(IPAddress.Parse("192.168.47.30"), 24, 7);
        var vpn = new LanAddresses.Link(IPAddress.Parse("192.168.47.40"), 16, 13);
        var sharedSubnet = IPAddress.Parse("192.168.47.1");
        var vpnOnly = IPAddress.Parse("192.168.46.1");
        var candidates = new[] { sharedSubnet, vpnOnly, wifi.Address, IPAddress.Parse("192.168.47.0"),
            IPAddress.Parse("192.168.47.255"), IPAddress.Parse("203.0.113.1"), IPAddress.IPv6Loopback };
        Check(LanAddresses.OnLinkGateways([wifi], candidates).SequenceEqual([new(sharedSubnet, wifi.Index)]),
            "hotspot probes target only the on-link private gateway");
        Check(LanAddresses.IsLocal(sharedSubnet, null, wifi.Index, [wifi, vpn]) &&
            !LanAddresses.IsLocal(vpnOnly, null, wifi.Index, [wifi, vpn]) &&
            LanAddresses.IsLocal(vpnOnly, vpn.Address, null, [wifi, vpn]), "one adapter cannot extend the subnet of another");

        var publicLink = new LanAddresses.Link(IPAddress.Parse("203.0.113.42"), 24, 8);
        var publicGateway = IPAddress.Parse("203.0.113.1");
        Check(!LanAddresses.OnLinkGateways([publicLink], [publicGateway]).Any() &&
            LanAddresses.IsLocal(publicGateway, null, publicLink.Index, [publicLink]), "ordinary LAN still accepts on-link peers on an IPv4 range with public addresses");
        Check(!LanAddresses.OnLinkGateways([wifi with { PrefixLength = 8 }], [sharedSubnet]).Any() &&
            !LanAddresses.OnLinkGateways([wifi with { PrefixLength = 31 }], [sharedSubnet]).Any(), "hotspot subnet matches Android limits");

        var wifiIndices = NetworkInterface.GetAllNetworkInterfaces()
            .Where(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && adapter.Supports(NetworkInterfaceComponent.IPv4))
            .Select(adapter => adapter.GetIPProperties().GetIPv4Properties().Index).ToHashSet();
        var eligibleGateways = LanAddresses.HotspotGateways();
        Check(eligibleGateways.All(gateway => wifiIndices.Contains(gateway.InterfaceIndex)), "Windows native lookup selects only Wi-Fi gateways");
        Console.WriteLine($"WINDOWS HOTSPOT_SUBNET_SCOPE PASS (eligible Wi-Fi gateways on test host: {eligibleGateways.Length})");
    }

    private static async Task CheckIdleAsync(UdpClient hotspot)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try { await hotspot.ReceiveAsync(limit.Token); }
        catch (OperationCanceledException) when (limit.IsCancellationRequested) { return; }
        throw new InvalidOperationException("Idle discovery sent a probe without an open pairing window or an offline device.");
    }

    private static async Task CheckProbeAsync(UdpClient hotspot, LanBridge bridge)
    {
        using var limit = new CancellationTokenSource(ReceiveLimit);
        var probe = await hotspot.ReceiveAsync(limit.Token);
        Check(probe.RemoteEndPoint.Address.Equals(IPAddress.Loopback) && probe.RemoteEndPoint.Port == bridge.DiscoveryPort &&
            probe.Buffer.Length == 320 && LanWire.Decode(probe.Buffer) == new Packet("probe") { V = 1 },
            "anonymous padded probe originates from the discovery socket");
    }

    private static async Task CheckDiscoveryAfterClosedPortAsync(LanBridge bridge, UdpClient phone, string phoneId)
    {
        using (var vanishedPhone = OpenUdp())
            await ScanAsync(vanishedPhone, bridge, new string('d', 64), expectingOpen: true);
        bridge.Reconnect();
        Check((await ReceiveAsync(phone, bridge.DiscoveryPort)).T == "device", "manual refresh contacted a known scan socket");
        await Task.Delay(150);
        await ScanAsync(phone, bridge, phoneId, expectingOpen: true);
    }

    private static async Task<Packet> ScanAsync(UdpClient phone, LanBridge bridge, string id, bool expectingOpen)
    {
        var scan = LanWire.Encode(new("scan") { Id = id, Name = "Hotspot Test Phone", Open = true });
        await phone.SendAsync(scan, new IPEndPoint(IPAddress.Loopback, bridge.DiscoveryPort));
        var device = await ReceiveAsync(phone, bridge.DiscoveryPort);
        Check(device.T == "device" && device.Port == bridge.Port && device.Open == expectingOpen, "scan returned the current TCP listener");
        return device;
    }

    private static async Task<Packet> ReceiveAsync(UdpClient socket, int? port)
    {
        using var limit = new CancellationTokenSource(ReceiveLimit);
        var result = await socket.ReceiveAsync(limit.Token);
        Check(result.RemoteEndPoint.Address.Equals(IPAddress.Loopback) && (port is null || result.RemoteEndPoint.Port == port),
            "UDP reply is from the selected loopback address and discovery port");
        return LanWire.Decode(result.Buffer);
    }

    private static async Task ResumeAsync(LanBridge restarted, Packet device, DeviceTrust clientIdentity, string association)
    {
        using var timeout = new CancellationTokenSource(ReceiveLimit);
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync(IPAddress.Loopback, device.Port!.Value, timeout.Token);
        using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false,
            (_, certificate, _, _) => certificate is not null && LanWire.Identity(certificate.GetRawCertData()) == device.Id);
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = "LocalBridge",
            ClientCertificates = [clientIdentity.Certificate],
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            AllowTlsResume = false
        }, timeout.Token);
        Check(tls.IsEncrypted && tls.IsMutuallyAuthenticated, "rediscovered listener has the pinned identity and requires a client certificate");
        await LanWire.WriteAsync(tls, new("resume") { Value = association }, timeout.Token);
        Check((await LanWire.ReadAsync(tls, timeout.Token)).T == "ready", "rediscovered connection resumed the stored pairing");
        Check(restarted.Snapshot.Devices.Single() is { Online: true, Permissions: { Files: true, Text: true, Codes: false } },
            "saved permissions and mutual TLS after rediscovery");
    }

    private static UdpClient OpenUdp() => new(new IPEndPoint(IPAddress.Loopback, 0));

    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
    }
}
