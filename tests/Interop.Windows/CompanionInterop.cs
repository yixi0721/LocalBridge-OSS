using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using LocalBridge.Windows.Connection;

internal static class CompanionInterop
{
    public static async Task VerifyOffersAsync(bool failuresOnly = false)
    {
        if (failuresOnly) VerifyAdvertisingLifecycle();
        var vector = Guid.Parse("ee24b98b-8e17-4e2f-924f-a7214d3a8253");
        var fixtureKey = Enumerable.Range(0, 32).Select(value => (byte)value).ToArray();
        var nonce = fixtureKey[..8];
        Check(LanWire.Hex(CompanionWire.Tag(fixtureKey, vector, "challenge", nonce, 12)) == "d04b82f3353d4bdee7e09326" &&
            LanWire.Hex(CompanionWire.Tag(fixtureKey, vector, "response", nonce, 16)) == "57cb5b88d7ef71aa55d5cd9cb370c846",
            "shared HMAC test vector");
        var directory = Directory.CreateTempSubdirectory("LocalBridge-CompanionInterop-");
        var key = "LocalBridge Companion Interop " + Guid.NewGuid().ToString("N");
        var phoneKey = key + " Phone";
        try
        {
            using var phoneIdentity = new DeviceTrust(Path.Combine(directory.FullName, "phone"), phoneKey);
            var identity = phoneIdentity.Certificate;
            var peerId = phoneIdentity.Id;
            var pairing = LanWire.Hex(RandomNumberGenerator.GetBytes(32));
            using (var trust = new DeviceTrust(directory.FullName, key))
                trust.Put(new(peerId, "Interop Phone", pairing, DevicePermissions.Initial with { Codes = true }));
            var publisher = new Publisher();
            var clock = new Clock();
            await using var bridge = new LanBridge(directory.FullName, key, "Interop PC", IPAddress.Loopback,
                discoveryPort: 0, companionPublisher: publisher, companionClock: clock);
            using var peer = await Peer.ResumeAsync(bridge, identity, pairing);

            if (failuresOnly)
            {
                await peer.PingAsync(true);
                await WaitForAsync(() => bridge.GetCompanionStatus(peerId).CanStart);
                await VerifyFailuresAsync(bridge, peerId, peer, publisher, identity, pairing);
                return;
            }

            var legacy = await peer.PingAsync(null);
            Check(legacy is { T: "pong", Id: null, Name: null, Allow: true }, "legacy frame preserves existing permission");
            Check(!await bridge.BeginCompanionOfferAsync(peerId) && !publisher.Next.Started.Task.IsCompleted,
                "legacy peer cannot reach the publisher");
            var migrated = await peer.PingAsync(false);
            Check(migrated is { Id: CompanionWire.Capability, Allow: true } && CompanionWire.IsId(migrated.Name),
                "existing permission receives an epoch when a companion-capable version connects");
            var stored = File.ReadAllText(Path.Combine(directory.FullName, "devices.json"));
            Check(stored.Contains(migrated.Name!, StringComparison.Ordinal), "legacy permission epoch is durable");
            await WaitForAsync(() => bridge.GetCompanionStatus(peerId).Supported);
            Check(bridge.SetPermissions(peerId, DevicePermissions.Initial), "revoke the migrated permission");
            Check((await peer.ReadAsync()).T == "companionRevoked", "migration preserves withdrawal");
            Check(await peer.PingAsync(true) is { Id: CompanionWire.Capability, Allow: false }, "selected with no permission");
            Check(bridge.SetPermissions(peerId, DevicePermissions.Initial with { Codes = true }), "computer acceptance");
            Check(!await bridge.BeginCompanionOfferAsync(peerId) && !publisher.Next.Started.Task.IsCompleted,
                "new permission waits until the phone sees its epoch");
            var unselected = await peer.PingAsync(false);
            var codeGrant = unselected.Name;
            Check(unselected is { T: "pong", Id: CompanionWire.Capability, Allow: true } &&
                CompanionWire.IsId(codeGrant), "permission epoch supplied to negotiated peer");
            Check(!await bridge.BeginCompanionOfferAsync(peerId) && !publisher.Next.Started.Task.IsCompleted,
                "unselected phone cannot reach the publisher");
            await peer.PingAsync(true);
            await WaitForAsync(() => bridge.GetCompanionStatus(peerId).CanStart);

            var delayed = publisher.Next = new Lease(delayed: true);
            var canceledStart = bridge.BeginCompanionOfferAsync(peerId);
            await delayed.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            bridge.CancelCompanionOffer(peerId);
            Check((await peer.ReadAsync()).T == "companionCancel", "start canceled");
            Check(!await bridge.BeginCompanionOfferAsync(peerId), "retry held until canceled start is disposed");
            delayed.Release();
            Check(!await canceledStart && delayed.Disposed, "late start disposed without an offer");
            await WaitForAsync(() => bridge.GetCompanionStatus(peerId).CanStart);
            Check(bridge.GetCompanionStatus(peerId) is { Phase: CompanionOfferPhase.Canceled, Failure: null },
                "cancel is not a Bluetooth failure");

            var beacon = publisher.Next = new Lease();
            Check(await bridge.BeginCompanionOfferAsync(peerId), "approved offer advertised");
            var offer = await peer.ReadAsync();
            ServeProof(offer, beacon);
            await peer.SendAsync(new("companionDecision") { Id = Guid.NewGuid().ToString("D"), Allow = true });
            await peer.SendAsync(new("companionDecision") { Id = offer.Id, Allow = true });
            Check(await peer.ReadAsync() is { T: "companionAck" } ack && ack.Id == offer.Id, "same TLS offer acknowledged");
            await WaitForAsync(() => beacon.Disposed && bridge.GetCompanionStatus(peerId).Phase == CompanionOfferPhase.Verified);
            await peer.SendAsync(new("companionDecision") { Id = Guid.NewGuid().ToString("D"), Allow = false });
            Check((await peer.PingAsync(true)).T == "pong" &&
                bridge.GetCompanionStatus(peerId).Phase == CompanionOfferPhase.Verified, "unrelated rejection ignored");
            await peer.SendAsync(new("companionDecision") { Id = offer.Id, Allow = false });
            await WaitForAsync(() => bridge.GetCompanionStatus(peerId) is { Phase: CompanionOfferPhase.Canceled, CanStart: true });
            var retry = publisher.Next = new Lease();
            Check(await bridge.BeginCompanionOfferAsync(peerId), "retry after the phone could not save the approved offer");
            var retryOffer = await peer.ReadAsync();
            ServeProof(retryOffer, retry);
            await peer.SendAsync(new("companionDecision") { Id = retryOffer.Id, Allow = true });
            Check(await peer.ReadAsync() is { T: "companionAck" } retryAck && retryAck.Id == retryOffer.Id, "retry acknowledged");
            await WaitForAsync(() => retry.Disposed && bridge.GetCompanionStatus(peerId).Phase == CompanionOfferPhase.Verified);

            using var samePair = await Peer.ResumeAsync(bridge, identity, pairing);
            Check((await samePair.PingAsync(true)).Name == codeGrant, "unchanged permission epoch after normal reconnect");
            await WaitForAsync(() => bridge.GetCompanionStatus(peerId).CanStart);
            Check(bridge.GetCompanionStatus(peerId).Phase == CompanionOfferPhase.Idle, "no old confirmation on replacement TLS");
            await samePair.SendAsync(new("companionDecision") { Id = offer.Id, Allow = true });
            Check((await samePair.PingAsync(true)).T == "pong", "late decision from old connection ignored");

            var nearDeadline = publisher.Next = new Lease();
            Check(await bridge.BeginCompanionOfferAsync(peerId), "near-deadline offer started");
            var expiring = await samePair.ReadAsync();
            clock.Advance(TimeSpan.FromSeconds(59));
            ServeProof(expiring, nearDeadline);
            clock.Advance(TimeSpan.FromSeconds(1));
            await samePair.SendAsync(new("companionDecision") { Id = expiring.Id, Allow = true });
            Check(await samePair.ReadAsync() is { T: "companionCancel" } expired && expired.Id == expiring.Id,
                "confirmation at deadline rejected after an otherwise valid BLE exchange");
            await WaitForAsync(() => nearDeadline.Disposed && bridge.GetCompanionStatus(peerId).Phase == CompanionOfferPhase.Expired);
            Check(bridge.GetCompanionStatus(peerId).Failure is null, "expiration is not a Bluetooth failure");
            Check((await samePair.PingAsync(true)).T == "pong", "no delayed completion after deadline");

            var targetChanged = publisher.Next = new Lease();
            Check(await bridge.BeginCompanionOfferAsync(peerId), "target switch offer started");
            var switching = await samePair.ReadAsync();
            await samePair.SendAsync(new("companionTarget") { Allow = false });
            Check(await samePair.ReadAsync() is { T: "companionCancel" } canceled && canceled.Id == switching.Id,
                "target switch cancels offer");
            await WaitForAsync(() => targetChanged.Disposed && !bridge.GetCompanionStatus(peerId).Selected);
            Check(!await bridge.BeginCompanionOfferAsync(peerId), "cannot restart for old selection");
            Check(bridge.SetPermissions(peerId, DevicePermissions.Initial), "revoke Windows permission");
            Check((await samePair.ReadAsync()).T == "companionRevoked", "live Windows permission revocation");
            Check(bridge.SetPermissions(peerId, DevicePermissions.Initial with { Codes = true }), "grant Windows permission again");
            var regranted = await samePair.PingAsync(true);
            Check(CompanionWire.IsId(regranted.Name) && regranted.Name != codeGrant, "regrant has a new epoch");
            Console.WriteLine("WINDOWS COMPANION_LEGACY_MIGRATION_SELECTION_PROOF_CANCELLATION_EXPIRY_RECONNECT_REVOCATION PASS");
        }
        finally { Cleanup(directory, key, phoneKey); }
    }

    private static void VerifyAdvertisingLifecycle()
    {
        var clock = new Clock();
        var recovered = new CompanionAdvertisingLifecycle(CancellationToken.None, clock);
        Check(recovered.Observe(CompanionAdvertisementState.Created).Kind == CompanionAdvertisementChangeKind.None,
            "created is not an advertisement");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Check(recovered.Observe(CompanionAdvertisementState.Aborted).Kind == CompanionAdvertisementChangeKind.None,
            "a startup Aborted event with BluetoothError.Success waits for a verified Started event");
        clock.Advance(TimeSpan.FromMilliseconds(21));
        Check(recovered.Observe(CompanionAdvertisementState.Started).Kind == CompanionAdvertisementChangeKind.Started,
            "the observed same-instance Started event makes the advertisement available");
        Check(recovered.Observe(CompanionAdvertisementState.Aborted) is
            { Kind: CompanionAdvertisementChangeKind.Stopped, Failure: CompanionFailureReason.AdvertisingStopped },
            "an abort after startup stops the advertisement");

        var neverRecovered = new CompanionAdvertisingLifecycle(CancellationToken.None, clock);
        neverRecovered.Observe(CompanionAdvertisementState.Aborted);
        clock.Advance(CompanionAdvertisingLifecycle.StartupLimit - TimeSpan.FromMilliseconds(1));
        Check(neverRecovered.ExpireStartup().Kind == CompanionAdvertisementChangeKind.None,
            "a transient abort retains the bounded startup window");
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Check(neverRecovered.ExpireStartup() is
            { Kind: CompanionAdvertisementChangeKind.StartFailed, Failure: CompanionFailureReason.AdvertisingFailed },
            "a persistent abort fails at the startup limit");
        Check(neverRecovered.Observe(CompanionAdvertisementState.Started).Kind == CompanionAdvertisementChangeKind.None,
            "a late event cannot revive an expired startup");

        var silent = new CompanionAdvertisingLifecycle(CancellationToken.None, clock);
        clock.Advance(CompanionAdvertisingLifecycle.StartupLimit);
        Check(silent.ExpireStartup().Kind == CompanionAdvertisementChangeKind.StartFailed,
            "starting without any success event does not become an offer");
        var late = new CompanionAdvertisingLifecycle(CancellationToken.None, clock);
        clock.Advance(CompanionAdvertisingLifecycle.StartupLimit);
        Check(late.Observe(CompanionAdvertisementState.Started).Kind == CompanionAdvertisementChangeKind.StartFailed,
            "an event arriving at the deadline fails even before the timer callback");

        using var stop = new CancellationTokenSource();
        var canceled = new CompanionAdvertisingLifecycle(stop.Token, clock);
        canceled.Observe(CompanionAdvertisementState.Aborted);
        stop.Cancel();
        clock.Advance(CompanionAdvertisingLifecycle.StartupLimit);
        Check(canceled.ExpireStartup().Kind == CompanionAdvertisementChangeKind.None &&
            canceled.Observe(CompanionAdvertisementState.Started).Kind == CompanionAdvertisementChangeKind.None,
            "cancellation wins over the deadline and a late successful event");

        var incomplete = new CompanionAdvertisingLifecycle(CancellationToken.None, clock);
        Check(incomplete.Observe(CompanionAdvertisementState.Incomplete) is
            { Kind: CompanionAdvertisementChangeKind.StartFailed, Failure: CompanionFailureReason.AdvertisementIncomplete },
            "an incomplete advertisement does not become an offer");
        var denied = new CompanionAdvertisingLifecycle(CancellationToken.None, clock);
        Check(denied.Observe(CompanionAdvertisementState.Aborted, CompanionFailureReason.AccessDenied) is
            { Kind: CompanionAdvertisementChangeKind.StartFailed, Failure: CompanionFailureReason.AccessDenied },
            "an abort with an explicit error fails immediately");
        var stopped = new CompanionAdvertisingLifecycle(CancellationToken.None, clock);
        Check(stopped.Observe(CompanionAdvertisementState.Stopped) is
            { Kind: CompanionAdvertisementChangeKind.StartFailed, Failure: CompanionFailureReason.AdvertisingFailed },
            "a stopped event before startup fails immediately");
        Console.WriteLine("WINDOWS COMPANION_ADVERTISING_EVENT_REPLAY PASS");
    }

    private static async Task VerifyFailuresAsync(LanBridge bridge, string peerId, Peer peer, Publisher publisher,
        X509Certificate2 identity, string pairing)
    {
        async Task ObserveAsync(CompanionFailureReason reason)
        {
            Check((await peer.ReadAsync()).T == "companionCancel", $"{reason} cancels the request");
            await WaitForAsync(() => bridge.GetCompanionStatus(peerId) is { CanStart: true, ExpiresAt: null });
            var status = bridge.GetCompanionStatus(peerId);
            Console.WriteLine($"WINDOWS COMPANION {reason} {status.Phase} {status.Failure}");
            Check(status.Phase == CompanionOfferPhase.Unavailable && status.Failure == reason, $"{reason} is reported");
        }

        foreach (var reason in new[]
        {
            CompanionFailureReason.BluetoothUnavailable, CompanionFailureReason.BluetoothOff,
            CompanionFailureReason.AccessDenied, CompanionFailureReason.ServiceCreationFailed,
            CompanionFailureReason.AdvertisingFailed, CompanionFailureReason.AdvertisementIncomplete,
        })
        {
            var lease = publisher.Next = new Lease(delayed: true);
            var started = bridge.BeginCompanionOfferAsync(peerId);
            await lease.Started.Task.WaitAsync(TimeSpan.FromSeconds(4));
            lease.Ready.TrySetException(new CompanionBeaconException(reason));
            Check(!await started && lease.Disposed, $"{reason} releases publication without sending an offer");
            await ObserveAsync(reason);
        }

        var endedBeforeStart = publisher.Next = new Lease();
        endedBeforeStart.StopUnexpectedly();
        Check(!await bridge.BeginCompanionOfferAsync(peerId), "a beacon already stopped when startup returns cannot send an offer");
        await ObserveAsync(CompanionFailureReason.AdvertisingStopped);
        Check(endedBeforeStart.Disposed, "already stopped publication is disposed");

        var active = publisher.Next = new Lease();
        Check(await bridge.BeginCompanionOfferAsync(peerId), "complete advertisement sends an offer");
        var stoppedOffer = await peer.ReadAsync();
        ServeProof(stoppedOffer, active);
        active.StopUnexpectedly();
        await peer.SendAsync(new("companionDecision") { Id = stoppedOffer.Id, Allow = true });
        await ObserveAsync(CompanionFailureReason.AdvertisingStopped);
        Check(active.Disposed, "failed publication releases the beacon before retry");

        var interrupted = publisher.Next = new Lease();
        Check(await bridge.BeginCompanionOfferAsync(peerId), "retry reaches the peer after the previous stop");
        Check((await peer.ReadAsync()).T == "companionOffer", "new offer reached the peer before disconnection");
        peer.Dispose();
        await WaitForAsync(() => interrupted.Disposed && bridge.GetCompanionStatus(peerId) is
            { Phase: CompanionOfferPhase.Unavailable, Failure: CompanionFailureReason.PhoneDisconnected, CanStart: false, ExpiresAt: null });
        Check(!await bridge.BeginCompanionOfferAsync(peerId), "disconnected session cannot retry");
        using var reconnected = await Peer.ResumeAsync(bridge, identity, pairing);
        await reconnected.PingAsync(true);
        await WaitForAsync(() => bridge.GetCompanionStatus(peerId) is { Phase: CompanionOfferPhase.Idle, Failure: null, CanStart: true });
        Console.WriteLine("WINDOWS COMPANION PhoneDisconnected Unavailable RECONNECTED");
        Console.WriteLine("WINDOWS COMPANION_FAILURE_REASONS PASS");
    }

    public static async Task ServeAndroidAsync(IPAddress address)
    {
        var directory = Directory.CreateTempSubdirectory("LocalBridge-CompanionAndroidInterop-");
        var key = "LocalBridge Companion Android Interop " + Guid.NewGuid().ToString("N");
        try
        {
            var publisher = new Publisher();
            await using var bridge = new LanBridge(directory.FullName, key, "Companion Interop PC", address,
                discoveryPort: 0, companionPublisher: publisher);
            bridge.SetPairingOpen(true);
            Console.WriteLine($"READY {bridge.Port} {bridge.DiscoveryPort} {bridge.Id}");
            var abort = Task.Run(Console.ReadLine);
            var authorized = false;
            var offered = false;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(65));
            while (!limit.IsCancellationRequested)
            {
                if (abort.IsCompletedSuccessfully && abort.Result == "STOP") return;
                var state = bridge.Snapshot;
                if (state.Prompt is { } prompt)
                    bridge.RespondToPairing(prompt.RequestId, prompt.Name == "Companion Interop Android");
                if (state.Devices.SingleOrDefault() is { Online: true } phone)
                {
                    if (!authorized) authorized = bridge.SetPermissions(phone.Id, phone.Permissions with { Codes = true });
                    if (!offered && bridge.GetCompanionStatus(phone.Id).CanStart)
                        offered = await bridge.BeginCompanionOfferAsync(phone.Id);
                    if (offered && publisher.Next.Disposed && !bridge.GetCompanionStatus(phone.Id).Selected &&
                        bridge.Texts.Snapshot.Any(text => text.Incoming && text.Text == "companion-fixture/complete"))
                    {
                        Check(bridge.GetCompanionStatus(phone.Id).Phase != CompanionOfferPhase.Verified, "offline fixture never authorizes");
                        Check(bridge.SendText(phone.Id, "companion-fixture/passed") is not null, "interop confirmation");
                        await Task.Delay(350);
                        Console.WriteLine("WINDOWS COMPANION_ANDROID_NEGOTIATION_AND_CANCEL PASS");
                        Console.WriteLine("WINDOWS PASS");
                        return;
                    }
                }
                await Task.Delay(30);
            }
            throw new TimeoutException("Companion Android interop timed out.");
        }
        finally { Cleanup(directory, key); }
    }

    private static void ServeProof(Packet offer, Lease beacon)
    {
        Check(offer is { T: "companionOffer", Id: not null, Value: not null, Port: >= 1 and <= 60 }, "negotiated offer");
        var proof = beacon.Proof ?? throw new InvalidOperationException("No fixture proof.");
        var secret = Convert.FromBase64String(offer.Value!);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(8);
            var challenge = nonce.Concat(CompanionWire.Tag(secret, proof.Service, "challenge", nonce, 12)).ToArray();
            Check(proof.Service.ToString("D") == offer.Id, "same advertisement and LAN offer identity");
            Check(!proof.AcceptChallenge("second fixture", new byte[20]), "wrong challenge avoids reserving the proof");
            Check(proof.AcceptChallenge("phone fixture", challenge), "valid BLE challenge");
            Check(proof.TakeResponse("second fixture") is null, "different GATT session cannot read response");
            var response = proof.TakeResponse("phone fixture");
            Check(response is not null && CryptographicOperations.FixedTimeEquals(
                response, CompanionWire.Tag(secret, proof.Service, "response", nonce, 16)), "right GATT proof");
            Check(proof.TakeResponse("phone fixture") is null && !proof.AcceptChallenge("phone fixture", challenge),
                "one-time proof rejects replay");
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static async Task WaitForAsync(Func<bool> predicate)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (!predicate()) await Task.Delay(15, limit.Token);
    }

    private static void Cleanup(DirectoryInfo directory, params string[] keys)
    {
        foreach (var key in keys.Where(CngKey.Exists))
        {
            using var handle = CngKey.Open(key);
            handle.Delete();
        }
        directory.Delete(recursive: true);
    }

    private static void Check(bool value, string step)
    {
        if (!value) throw new InvalidOperationException(step);
    }

    private sealed class Publisher : ICompanionBeaconPublisher
    {
        public Lease Next { get; set; } = new();
        public async Task<ICompanionBeacon> StartAsync(CompanionProof proof, CancellationToken cancellation)
        {
            var lease = Next;
            lease.Proof = proof;
            lease.Started.TrySetResult();
            try
            {
                await lease.Ready.Task.ConfigureAwait(false);
                return lease;
            }
            catch
            {
                await lease.DisposeAsync();
                throw;
            }
        }
    }

    private sealed class Lease : ICompanionBeacon
    {
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Stopped => _stopped.Task;
        public bool Disposed => _disposed.Task.IsCompleted;
        public CompanionProof? Proof { get; set; }

        public Lease(bool delayed = false) { if (!delayed) Release(); }
        public void Release() => Ready.TrySetResult();
        public void StopUnexpectedly() => _stopped.TrySetResult();
        public ValueTask DisposeAsync()
        {
            _stopped.TrySetResult();
            _disposed.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        private long _ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _ticks);
        public void Advance(TimeSpan duration) => Interlocked.Add(ref _ticks, duration.Ticks);
    }

    private sealed class Peer(TcpClient socket, SslStream stream) : IDisposable
    {
        public static async Task<Peer> ResumeAsync(LanBridge bridge, X509Certificate2 identity, string pairing)
        {
            var socket = new TcpClient() { NoDelay = true };
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await socket.ConnectAsync(IPAddress.Loopback, bridge.Port, limit.Token);
                var stream = new SslStream(socket.GetStream());
                await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "LocalBridge",
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    ClientCertificates = new X509CertificateCollection(new X509Certificate[] { identity }),
                    LocalCertificateSelectionCallback = (_, _, _, _, _) => identity,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is not null &&
                        LanWire.Identity(certificate.GetRawCertData()) == bridge.Id,
                }, limit.Token);
                var peer = new Peer(socket, stream);
                await peer.SendAsync(new("resume") { Value = pairing });
                Check((await peer.ReadAsync()).T == "ready", "authenticated pairing resumed");
                return peer;
            }
            catch { socket.Dispose(); throw; }
        }

        public async Task<Packet> PingAsync(bool? selected)
        {
            await SendAsync(new("ping") { Open = true, Id = selected is null ? null : CompanionWire.Capability, Allow = selected });
            return await ReadAsync();
        }

        public async Task<Packet> ReadAsync()
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            return await LanWire.ReadAsync(stream, limit.Token);
        }

        public async Task SendAsync(Packet packet)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            await LanWire.WriteAsync(stream, packet, limit.Token);
        }

        public void Dispose() { stream.Dispose(); socket.Dispose(); }
    }
}
