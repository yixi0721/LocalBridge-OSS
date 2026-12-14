using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace LocalBridge.Windows.Connection;

internal sealed record NearbyDevice(string Id, string Name);
internal sealed record ConnectedDevice(string Id, string Name, DevicePermissions Permissions, bool Online, bool TextReady = false);
internal sealed record PairingPrompt(Guid RequestId, string Name, string Code);
internal sealed record BridgeSnapshot(ConnectedDevice[] Devices, NearbyDevice[] Nearby, PairingPrompt? Prompt, string? Issue);

internal sealed partial class LanBridge : IAsyncDisposable
{
    private sealed record Phone(NearbyDevice Device, IPEndPoint Endpoint, int InterfaceIndex, long SeenAt, bool Open);
    private sealed class PairAttempt(string id)
    {
        public string Id { get; } = id;
        public Guid RequestId { get; } = Guid.NewGuid();
        public TaskCompletionSource<bool> Decision { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public PairingPrompt? Prompt { get; set; }
        public bool Revoked { get; set; }
    }

    private sealed class Session(TcpClient client, SslStream stream)
    {
        private readonly SemaphoreSlim _writer = new(1);
        public bool TextReady { get; set; }
        public bool CompanionSupported { get; set; }
        public bool CompanionSelected { get; set; }
        public string? CompanionCodeGrantSent { get; set; }

        public Task SendAsync(Packet packet, CancellationToken cancellation) =>
            SendAsync(() => LanWire.WriteAsync(stream, packet, cancellation), cancellation);

        public async Task<bool> SendIfAsync(Func<Packet?> packet, CancellationToken cancellation)
        {
            await _writer.WaitAsync(cancellation).ConfigureAwait(false);
            try
            {
                cancellation.ThrowIfCancellationRequested();
                if (packet() is not { } allowed) return false;
                await LanWire.WriteAsync(stream, allowed, cancellation).ConfigureAwait(false);
                return true;
            }
            finally { _writer.Release(); }
        }

        public Task SendFileAsync(FileFrame frame, CancellationToken cancellation) =>
            SendAsync(() => stream.WriteAsync(frame.Encode(), cancellation).AsTask(), cancellation);

        private async Task SendAsync(Func<Task> write, CancellationToken cancellation)
        {
            await _writer.WaitAsync(cancellation).ConfigureAwait(false);
            try { await write().ConfigureAwait(false); }
            finally { _writer.Release(); }
        }

        public void Close() => client.Dispose();
    }

    private static readonly TimeSpan HandshakeLimit = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DecisionLimit = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan HeartbeatLimit = TimeSpan.FromSeconds(12);
    private const SocketOptionName IpUnicastInterface = (SocketOptionName)31; // Winsock IP_UNICAST_IF.
    internal static readonly TraceSource ConnectionTrace = new("LocalBridge.Connection");
    private readonly string _name;
    private readonly IPAddress _listenAddress;
    private readonly DeviceTrust _trust;
    private readonly SslStreamCertificateContext _certificate;
    private readonly TcpListener _tcp;
    private readonly Socket _udp;
    private readonly Func<DiscoveryGateway[]> _hotspotGateways;
    private readonly int _hotspotProbePort;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _capacity = new(24);
    private readonly SemaphoreSlim _probeWake = new(0, 1);
    private readonly object _gate = new();
    private readonly object _discoveryWrite = new();
    private readonly HashSet<Task> _handlers = [];
    private readonly Dictionary<string, Phone> _phones = new();
    private readonly Dictionary<string, Session> _sessions = new();
    private readonly Task[] _loops;
    private PairAttempt? _attempt;
    private string? _inviteId;
    private long _inviteUntil;
    private bool _pairingOpen;
    private string? _issue;

    public event Action? Changed;
    public event Action<VerificationCode>? VerificationCodeReceived;
    public string Id => _trust.Id;
    public int Port { get; }
    public int DiscoveryPort { get; }
    public FileTransfers Files { get; }
    public TextTransfers Texts { get; }

    public LanBridge(string directory, string keyName, string name,
        IPAddress? listenAddress = null, int discoveryPort = LanWire.DiscoveryPort, Func<bool, ReceiveTarget>? receiveTarget = null,
        Action<string>? textReceived = null, ICompanionBeaconPublisher? companionPublisher = null,
        TimeProvider? companionClock = null, Func<DiscoveryGateway[]>? hotspotGateways = null,
        int hotspotProbePort = LanWire.HotspotProbePort)
    {
        _name = LanWire.Name(name) ?? "Windows";
        _companionPublisher = companionPublisher;
        _companionClock = companionClock ?? TimeProvider.System;
        _listenAddress = listenAddress ?? IPAddress.Any;
        _hotspotGateways = hotspotGateways ?? (_listenAddress.Equals(IPAddress.Any) ? LanAddresses.HotspotGateways : () => []);
        _hotspotProbePort = hotspotProbePort;
        _trust = new(directory, keyName);
        _tcp = new TcpListener(_listenAddress, 0);
        _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _certificate = SslStreamCertificateContext.Create(_trust.Certificate, null, offline: true);
            _tcp.Start(32);
            _udp.ExclusiveAddressUse = true;
            _udp.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.PacketInformation, true);
            _udp.Bind(new IPEndPoint(_listenAddress, discoveryPort));
            Port = ((IPEndPoint)_tcp.LocalEndpoint).Port;
            DiscoveryPort = ((IPEndPoint)_udp.LocalEndPoint!).Port;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            Files = new(Path.Combine(directory, "transfers"), receiveTarget ?? (_ => throw new DirectoryNotFoundException()));
            Texts = new(Path.Combine(directory, "texts"));
        }
        catch
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _udp.Dispose();
            _tcp.Stop();
            _trust.Dispose();
            _stop.Dispose();
            _capacity.Dispose();
            _probeWake.Dispose();
            throw;
        }
        Texts.Received += textReceived;
        _loops = [Task.Run(AcceptAsync), Task.Run(DiscoverAsync), Task.Run(ExpireAsync), Task.Run(ProbeHotspotAsync)];
    }

    public BridgeSnapshot Snapshot
    {
        get
        {
            lock (_gate)
                return new(_trust.Devices.Values.OrderBy(device => device.Name)
                    .Select(device => new ConnectedDevice(device.Id, device.Name, device.Permissions,
                        _sessions.ContainsKey(device.Id), _sessions.GetValueOrDefault(device.Id)?.TextReady == true)).ToArray(),
                    _phones.Values.Where(phone => phone.Open && !_trust.Devices.ContainsKey(phone.Device.Id))
                        .Select(phone => phone.Device).OrderBy(device => device.Name).ToArray(),
                    _attempt?.Prompt, _issue);
        }
    }

    public string? PairingUri
    {
        get
        {
            var addresses = _listenAddress.Equals(IPAddress.Any) ? LanAddresses.Advertised() : [_listenAddress];
            return addresses.Length == 0 ? null : $"localbridge://pair/v1/{Port}/{Id}/{string.Join(',', addresses.Select(address => address.ToString()))}";
        }
    }

    public void SetPairingOpen(bool open)
    {
        lock (_gate)
        {
            if (_pairingOpen == open) return;
            _pairingOpen = open;
            if (!open) _inviteId = null;
            _issue = null;
        }
        Changed?.Invoke();
        Reconnect();
    }

    public bool Invite(string id)
    {
        Phone? phone;
        lock (_gate)
        {
            if (!_pairingOpen || _attempt is not null || !_phones.TryGetValue(id, out phone) || !phone.Open)
                return false;
            _inviteId = id;
            _inviteUntil = Environment.TickCount64 + 20_000;
        }
        SendPresence(phone, "invite", id);
        return true;
    }

    public void Reconnect()
    {
        Phone[] phones;
        lock (_gate) phones = _phones.Values.ToArray();
        if (phones.Length > 0)
            _ = Task.Run(() => { foreach (var phone in phones) SendPresence(phone); });
        WakeHotspotProbe();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args)
    {
        TraceConnection("network_address_changed");
        WakeHotspotProbe();
        Changed?.Invoke();
    }

    private static void TraceConnection(string state, TraceEventType level = TraceEventType.Information)
    {
        if (ConnectionTrace.Switch.ShouldTrace(level))
            ConnectionTrace.TraceEvent(level, 0, $"{DateTimeOffset.UtcNow:O} {state}");
    }

    public bool RespondToPairing(Guid requestId, bool allow)
    {
        lock (_gate)
            return _attempt is { } attempt && attempt.RequestId == requestId && attempt.Decision.TrySetResult(allow);
    }

    public bool Rename(string id, string name)
    {
        var label = LanWire.Name(name);
        return label is not null && UpdateDevice(id, device => device with { Name = label });
    }

    public bool SetPermissions(string id, DevicePermissions permissions)
    {
        if (!UpdateDevice(id, device => device with
            {
                Permissions = permissions,
                CompanionCodeGrant = permissions.Codes && CompanionEnabled
                    ? device.CompanionCodeGrant ?? Guid.NewGuid().ToString("D") : null,
            })) return false;
        if (!permissions.Files) Files.DenyIncoming(id);
        if (!permissions.Codes) RevokeCompanionPermission(id);
        return true;
    }

    public Guid? SendFiles(string id, string[] paths)
    {
        lock (_gate) return _trust.Devices.TryGetValue(id, out var device) ? Files.Send(id, device.Association, paths, device.Name) : null;
    }

    public Guid? ResendFiles(FileTransferRecord record)
    {
        lock (_gate) return _trust.Devices.TryGetValue(record.Peer, out var device) ?
            Files.Resend(record.Id, record.Incoming, device.Id, device.Association, device.Name) : null;
    }

    public Guid? SendText(string id, string text)
    {
        lock (_gate)
            return _sessions.GetValueOrDefault(id)?.TextReady == true && _trust.Devices.TryGetValue(id, out var device) ?
                Texts.Send(id, device.Association, device.Name, text) : null;
    }

    public bool IsVerificationCodeAuthorized(string peerId, string association)
    {
        lock (_gate)
            return _trust.Devices.GetValueOrDefault(peerId) is { } device &&
                device.Association == association && device.Permissions.Codes;
    }

    public async Task<bool> ClearHistoryAsync() => (await Task.WhenAll(Files.ClearHistoryAsync(), Texts.ClearHistoryAsync())
        .ConfigureAwait(false)).All(saved => saved);

    private bool UpdateDevice(string id, Func<SavedDevice, SavedDevice> update)
    {
        lock (_gate)
        {
            if (!_trust.Devices.TryGetValue(id, out var device)) return false;
            _trust.Put(update(device));
        }
        Changed?.Invoke();
        return true;
    }

    public async Task UnpairAsync(string id)
    {
        Session? session;
        string? association;
        lock (_gate)
        {
            association = _trust.Devices.GetValueOrDefault(id)?.Association;
            _trust.Remove(id);
            RevokePairAttempt(id);
            _sessions.Remove(id, out session);
        }
        if (association is not null)
        {
            Files.Forget(id, association);
            Texts.Forget(id, association);
        }
        CancelCompanionForPeer(id, session);
        Changed?.Invoke();
        if (session is null) return;
        using var timeout = Deadline(TimeSpan.FromSeconds(2));
        try { await session.SendAsync(new("revoked"), timeout.Token).ConfigureAwait(false); }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException) { }
        finally { session.Close(); }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _tcp.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false);
                var peer = (IPEndPoint)client.Client.RemoteEndPoint!;
                var local = (IPEndPoint)client.Client.LocalEndPoint!;
                if (!LanAddresses.IsLocal(peer.Address, local.Address) || !_capacity.Wait(0))
                {
                    client.Dispose();
                    continue;
                }

                var handler = HandleWithSlotAsync(client);
                lock (_gate) _handlers.Add(handler);
                _ = handler.ContinueWith(completed =>
                {
                    lock (_gate) _handlers.Remove(completed);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception error) when (_stop.IsCancellationRequested && (LanWire.IsSessionEnd(error) || error is ObjectDisposedException)) { }
    }

    private async Task HandleWithSlotAsync(TcpClient client)
    {
        try { await HandleAsync(client).ConfigureAwait(false); }
        finally { _capacity.Release(); }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using var socket = client;
        socket.NoDelay = true;
        using var stream = new SslStream(socket.GetStream());
        var session = new Session(socket, stream);
        string? peerId = null;
        FileLink? files = null;
        TextLink? texts = null;
        var stage = "handshake";
        try
        {
            using var begin = Deadline(HandshakeLimit);
            await stream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificateContext = _certificate,
                EnabledSslProtocols = WindowsPlatform.IsWindows11 ? SslProtocols.Tls12 | SslProtocols.Tls13 : SslProtocols.Tls12,
                ClientCertificateRequired = true,
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null && CertificateIsCurrent(certificate)
            }, begin.Token).ConfigureAwait(false);
            if (!stream.IsEncrypted || !stream.IsMutuallyAuthenticated || stream.RemoteCertificate is not { } remote) return;
            peerId = LanWire.Identity(remote.GetRawCertData());
            if (peerId == Id) return;

            var hello = await LanWire.ReadAsync(stream, begin.Token).ConfigureAwait(false);
            if (hello.T == "forget")
            {
                await ForgetAsync(peerId, hello.Value, session, begin.Token).ConfigureAwait(false);
                return;
            }

            var association = hello.T switch
            {
                "pair" when LanWire.Name(hello.Name) is { } name => await PairAsync(peerId, name, stream, session).ConfigureAwait(false),
                "resume" => hello.Value,
                _ => null
            };
            if (!LanWire.IsId(association)) return;

            Session? previous = null;
            string? peerName = null;
            bool allowed;
            lock (_gate)
            {
                allowed = _trust.Devices.TryGetValue(peerId, out var device) && device.Association == association;
                if (allowed)
                {
                    peerName = device!.Name;
                    _sessions.TryGetValue(peerId, out previous);
                    _sessions[peerId] = session;
                }
            }

            if (previous is not null)
            {
                CancelCompanionForPeer(peerId, previous);
                previous.Close();
            }
            using var ready = Deadline(HandshakeLimit);
            await session.SendAsync(new Packet(allowed ? "ready" : "revoked")
                { Name = allowed ? _name : null, Value = allowed ? "files" : null }, ready.Token).ConfigureAwait(false);
            if (!allowed) return;
            TraceConnection("session_ready");
            Changed?.Invoke();

            SavedDevice? CurrentPeer()
            {
                lock (_gate) return _sessions.GetValueOrDefault(peerId) == session &&
                    _trust.Devices.TryGetValue(peerId, out var saved) && saved.Association == association ? saved : null;
            }

            var supportsCodes = false;
            while (!_stop.IsCancellationRequested)
            {
                using var pulse = Deadline(HeartbeatLimit);
                stage = "read";
                var message = await LanWire.ReadActiveAsync(stream, files is not null, pulse.Token, texts is not null).ConfigureAwait(false);
                if (message.File is { } file)
                {
                    Files.OnFrame(files!, file);
                    continue;
                }
                if (message.Packet is { T: "text" or "textAck" } text && texts is not null)
                {
                    Texts.OnPacket(texts, text);
                    continue;
                }
                if (message.Packet is { T: "verificationCode" } code)
                {
                    if (supportsCodes && code is { Id: null, Name: null, Port: null, Open: null, Allow: null } &&
                        VerificationCode.IsValid(code.Value) && CurrentPeer()?.Permissions.Codes == true)
                        VerificationCodeReceived?.Invoke(new(peerId, association!, code.Value!));
                    continue;
                }
                if (session.CompanionSupported && message.Packet is { T: "companionDecision" } decision)
                {
                    await HandleCompanionDecisionAsync(peerId, session, decision).ConfigureAwait(false);
                    continue;
                }
                if (session.CompanionSupported && message.Packet is { T: "companionTarget" } target)
                {
                    if (target is { Id: null, Name: null, Port: null, Open: null, Value: null, Allow: { } selected })
                        CompanionCapabilityChanged(peerId, session, true, selected);
                    continue;
                }
                if (message.Packet is not { T: "ping" } ping) return;
                TraceConnection("ping_received", TraceEventType.Verbose);
                var supportsText = ping.Name == TransferText.Capability;
                supportsCodes = ping.Open == true;
                var supportsCompanion = CompanionEnabled && supportsCodes &&
                    ping.Id == CompanionWire.Capability && ping.Allow is not null;
                var permission = supportsCompanion ? CompanionPermission(peerId, session, association) : CurrentPeer();
                var companionCodeGrant = supportsCompanion && permission?.Permissions.Codes == true
                    ? permission.CompanionCodeGrant : null;
                stage = "pong_write";
                await session.SendAsync(new Packet("pong")
                    {
                        Id = supportsCompanion ? CompanionWire.Capability : null,
                        Name = companionCodeGrant,
                        Value = supportsText ? TransferText.Capability : null,
                        Allow = supportsCodes ? permission?.Permissions.Codes == true : null,
                    }, pulse.Token)
                    .ConfigureAwait(false);
                TraceConnection("pong_sent", TraceEventType.Verbose);
                CompanionCapabilityChanged(peerId, session, supportsCompanion, ping.Allow == true, companionCodeGrant,
                    fromHeartbeat: true);
                if (files is null && ping.Value == "files")
                {
                    files = new(peerId, association!, peerName, () => CurrentPeer()?.Permissions, frame =>
                    {
                        using var limit = Deadline(HandshakeLimit);
                        session.SendFileAsync(frame, limit.Token).GetAwaiter().GetResult();
                    }, session.Close);
                    Files.Attach(files);
                }
                if (texts is null && supportsText)
                {
                    texts = new(peerId, association!, peerName, () => CurrentPeer()?.Permissions.Text, packet =>
                    {
                        using var limit = Deadline(HandshakeLimit);
                        session.SendAsync(packet, limit.Token).GetAwaiter().GetResult();
                    }, session.Close);
                    if (!Texts.Attach(texts)) return;
                    lock (_gate) session.TextReady = true;
                    Changed?.Invoke();
                }
            }
        }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException or UnauthorizedAccessException)
        {
            if (!_stop.IsCancellationRequested)
                TraceConnection($"session_io_ended stage={stage} timeout={error is OperationCanceledException}");
            if (peerId is null)
                Trace.TraceInformation("LocalBridge TLS ended ({0}, {1}, {2:X8}).", error.GetType().Name,
                    error.InnerException?.GetType().Name, error.InnerException?.HResult ?? error.HResult);
        }
        finally
        {
            if (files is not null) Files.Detach(files);
            if (texts is not null) Texts.Detach(texts);
            var removed = false;
            lock (_gate)
                if (peerId is not null && _sessions.TryGetValue(peerId, out var current) && ReferenceEquals(current, session))
                    removed = _sessions.Remove(peerId);
            if (peerId is not null) CancelCompanionForPeer(peerId, session, disconnected: removed);
            if (removed)
            {
                TraceConnection("session_offline");
                WakeHotspotProbe();
                Changed?.Invoke();
            }
        }
    }

    private static bool CertificateIsCurrent(X509Certificate certificate)
    {
        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        var now = DateTime.Now;
        return leaf.NotBefore <= now && now <= leaf.NotAfter;
    }

    private async Task<string?> PairAsync(string peerId, string name, Stream stream, Session session)
    {
        PairAttempt? attempt;
        lock (_gate)
        {
            var invitationAllows = _inviteId is null || Environment.TickCount64 >= _inviteUntil || _inviteId == peerId;
            attempt = _pairingOpen && _attempt is null && invitationAllows && !_sessions.ContainsKey(peerId) ? new(peerId) : null;
            if (attempt is not null)
            {
                _attempt = attempt;
                _inviteId = null;
                _issue = null;
            }
        }
        using var exchange = Deadline(HandshakeLimit);
        if (attempt is null)
        {
            await session.SendAsync(new("denied"), exchange.Token).ConfigureAwait(false);
            return null;
        }

        var saved = false;
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(32);
            var commitment = LanWire.PairHash("commit/server", Id, peerId, nonce);
            await session.SendAsync(new("commit") { Name = _name, Value = LanWire.Hex(commitment) }, exchange.Token).ConfigureAwait(false);
            var otherCommit = await LanWire.ReadAsync(stream, exchange.Token).ConfigureAwait(false);
            if (otherCommit.T != "commit" || !LanWire.IsId(otherCommit.Value)) return null;
            await session.SendAsync(new("reveal") { Value = LanWire.Hex(nonce) }, exchange.Token).ConfigureAwait(false);
            var otherReveal = await LanWire.ReadAsync(stream, exchange.Token).ConfigureAwait(false);
            if (otherReveal.T != "reveal" || !LanWire.IsId(otherReveal.Value)) return null;
            var otherNonce = Convert.FromHexString(otherReveal.Value!);
            if (!CryptographicOperations.FixedTimeEquals(LanWire.PairHash("commit/client", Id, peerId, otherNonce),
                    Convert.FromHexString(otherCommit.Value!))) return null;

            var digits = BinaryPrimitives.ReadUInt32BigEndian(LanWire.PairHash("compare", Id, peerId, nonce, otherNonce)) % 1_000_000;
            var association = LanWire.Hex(LanWire.PairHash("association", Id, peerId, nonce, otherNonce));
            lock (_gate) attempt.Prompt = new(attempt.RequestId, name, digits.ToString("D6", CultureInfo.InvariantCulture));
            Changed?.Invoke();

            using var approval = Deadline(DecisionLimit);
            var other = LanWire.ReadAsync(stream, approval.Token);
            try
            {
                var first = await Task.WhenAny(attempt.Decision.Task, other).ConfigureAwait(false);
                if (first == other && await other.ConfigureAwait(false) is not { T: "decision", Allow: true }) return null;
                var allow = await attempt.Decision.Task.WaitAsync(approval.Token).ConfigureAwait(false);
                await session.SendAsync(new("decision") { Allow = allow }, approval.Token).ConfigureAwait(false);
                if (!allow || await other.ConfigureAwait(false) is not { T: "decision", Allow: true }) return null;
            }
            finally
            {
                await approval.CancelAsync().ConfigureAwait(false);
                try { await other.ConfigureAwait(false); }
                catch (Exception error) when (LanWire.IsSessionEnd(error)) { }
            }
            using var finish = Deadline(HandshakeLimit);
            if (await LanWire.ReadAsync(stream, finish.Token).ConfigureAwait(false) is not { T: "save" }) return null;
            Session? previous;
            lock (_gate)
            {
                if (attempt.Revoked) return null;
                _trust.Put(new(peerId, name, association, DevicePermissions.Initial));
                _sessions.Remove(peerId, out previous);
                saved = true;
            }
            previous?.Close();
            return association;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            lock (_gate) _issue = "storage";
            return null;
        }
        finally
        {
            lock (_gate)
            {
                _attempt = null;
                if (!saved) _issue ??= "pairEnded";
            }
            Changed?.Invoke();
        }
    }

    private async Task ForgetAsync(string id, string? association, Session request, CancellationToken cancellation)
    {
        Session? session = null;
        var removed = false;
        lock (_gate)
        {
            if (_trust.Devices.TryGetValue(id, out var device) && device.Association == association)
            {
                _trust.Remove(id);
                RevokePairAttempt(id);
                _sessions.Remove(id, out session);
                removed = true;
            }
        }
        session?.Close();
        if (removed)
        {
            Files.Forget(id, association!);
            Texts.Forget(id, association!);
            Changed?.Invoke();
        }
        await request.SendAsync(new("revoked"), cancellation).ConfigureAwait(false);
    }

    private void RevokePairAttempt(string id)
    {
        if (_attempt is not { } attempt || attempt.Id != id) return;
        attempt.Revoked = true;
        attempt.Decision.TrySetResult(false);
    }

    private async Task DiscoverAsync()
    {
        var buffer = new byte[LanWire.MaxDatagram + 1];
        var anyPeer = new IPEndPoint(IPAddress.Any, 0);
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                SocketReceiveMessageFromResult received;
                try
                {
                    received = await _udp.ReceiveMessageFromAsync(buffer, SocketFlags.None, anyPeer, _stop.Token).ConfigureAwait(false);
                }
                catch (SocketException error) when (error.SocketErrorCode is SocketError.ConnectionReset or SocketError.MessageSize)
                {
                    // A gateway without LocalBridge may reject a probe with ICMP Port Unreachable.
                    continue;
                }
                var endpoint = (IPEndPoint)received.RemoteEndPoint;
                var index = received.PacketInformation.Interface;
                if (received.ReceivedBytes > LanWire.MaxDatagram || (received.SocketFlags & SocketFlags.Truncated) != 0 ||
                    index == 0 || !LanAddresses.IsLocal(endpoint.Address, interfaceIndex: index)) continue;
                Packet packet;
                try { packet = LanWire.Decode(buffer.AsSpan(0, received.ReceivedBytes)); }
                catch (Exception error) when (error is JsonException or InvalidDataException) { continue; }
                if (packet is not { T: "scan", Open: not null } || !LanWire.IsId(packet.Id) || packet.Id == Id ||
                    LanWire.Name(packet.Name) is not { } name) continue;

                var phone = new Phone(new(packet.Id!, name), endpoint, index, Environment.TickCount64, packet.Open.Value);
                var changed = false;
                lock (_gate)
                {
                    // Preserve paired peers and bound the untrusted nearby list.
                    if (!_phones.ContainsKey(phone.Device.Id) && _phones.Count >= 64 && !_trust.Devices.ContainsKey(phone.Device.Id))
                        continue;
                    changed = !_phones.TryGetValue(phone.Device.Id, out var before) || before.Device != phone.Device || before.Open != phone.Open;
                    _phones[phone.Device.Id] = phone;
                }
                SendPresence(phone);
                if (changed) Changed?.Invoke();
            }
        }
        catch (Exception error) when (_stop.IsCancellationRequested && (LanWire.IsSessionEnd(error) || error is ObjectDisposedException)) { }
    }

    private void SendPresence(Phone phone, string type = "device", string? target = null)
    {
        if (!LanAddresses.IsLocal(phone.Endpoint.Address, interfaceIndex: phone.InterfaceIndex)) return;
        bool open;
        lock (_gate) open = _pairingOpen;
        var bytes = LanWire.Encode(new(type) { Id = Id, Name = _name, Port = Port, Open = open, Value = target });
        SendDiscovery(bytes, phone.Endpoint, phone.InterfaceIndex);
    }

    private void SendDiscovery(ReadOnlySpan<byte> bytes, IPEndPoint endpoint, int interfaceIndex)
    {
        lock (_discoveryWrite)
        {
            if (_stop.IsCancellationRequested) return;
            try
            {
                // The following datagram must use this interface, even when another adapter has the same subnet.
                _udp.SetSocketOption(SocketOptionLevel.IP, IpUnicastInterface, IPAddress.HostToNetworkOrder(interfaceIndex));
                _udp.SendTo(bytes, SocketFlags.None, endpoint);
            }
            catch (Exception error) when (error is SocketException or ObjectDisposedException) { }
        }
    }

    private void WakeHotspotProbe()
    {
        lock (_gate)
            if (!_stop.IsCancellationRequested && _probeWake.CurrentCount == 0) _probeWake.Release();
    }

    private async Task ProbeHotspotAsync()
    {
        const int initialDelay = 3000;
        const int maximumDelay = 30_000;
        var retryDelay = initialDelay;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                if (_probeWake.Wait(0)) retryDelay = initialDelay;
                bool open, needed;
                lock (_gate)
                {
                    open = _pairingOpen;
                    needed = open || _trust.Devices.Count > _sessions.Count;
                }
                if (!needed)
                {
                    retryDelay = initialDelay;
                    await _probeWake.WaitAsync(_stop.Token).ConfigureAwait(false);
                    continue;
                }

                foreach (var gateway in _hotspotGateways())
                    SendDiscovery(LanWire.HotspotProbe, new(gateway.Address, _hotspotProbePort), gateway.InterfaceIndex);

                var delay = open ? initialDelay : retryDelay;
                retryDelay = Math.Min(delay * 2, maximumDelay);
                if (await _probeWake.WaitAsync(delay, _stop.Token).ConfigureAwait(false)) retryDelay = initialDelay;
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    private async Task ExpireAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                int expired;
                lock (_gate)
                {
                    var past = Environment.TickCount64 - 11_000;
                    var old = _phones.Where(item => item.Value.SeenAt < past).Select(item => item.Key).ToArray();
                    foreach (var id in old) _phones.Remove(id);
                    expired = old.Length;
                }
                if (expired != 0) Changed?.Invoke();
            }
        }
        catch (OperationCanceledException) { }
    }

    private CancellationTokenSource Deadline(TimeSpan limit)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        timeout.CancelAfter(limit);
        return timeout;
    }

    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        await _stop.CancelAsync().ConfigureAwait(false);
        _udp.Dispose();
        _tcp.Stop();
        await Task.WhenAll(_loops).ConfigureAwait(false);
        Task[] handlers;
        lock (_gate) handlers = _handlers.ToArray();
        await Task.WhenAll(handlers).ConfigureAwait(false);
        await Files.DisposeAsync().ConfigureAwait(false);
        await Texts.DisposeAsync().ConfigureAwait(false);
        _trust.Dispose();
        lock (_gate) _probeWake.Dispose();
        _stop.Dispose();
    }
}
