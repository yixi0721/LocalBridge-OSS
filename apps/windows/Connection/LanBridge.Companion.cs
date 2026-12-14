using System.Security.Cryptography;

namespace LocalBridge.Windows.Connection;

internal sealed partial class LanBridge
{
    private sealed class CompanionOffer
    {
        public CompanionOffer(SavedDevice peer, Session session, CancellationTokenSource stop, TimeProvider clock,
            Func<CompanionOffer, bool> current)
        {
            Id = peer.Id;
            Association = peer.Association;
            CodeGrant = peer.CompanionCodeGrant!;
            Session = session;
            Stop = stop;
            Cancellation = stop.Token;
            Started = clock.GetTimestamp();
            Expires = clock.GetUtcNow().Add(CompanionLifetime);
            Proof = new(Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), () => current(this));
        }
        public string Id { get; }
        public string Association { get; }
        public string CodeGrant { get; }
        public Session Session { get; }
        public CancellationTokenSource Stop { get; }
        public CancellationToken Cancellation { get; }
        public CompanionProof Proof { get; }
        public DateTimeOffset Expires { get; }
        public long Started { get; }
        public TaskCompletionSource<bool> Offered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile Task? PublicationStopped;
        public bool AdvertisementEnded => PublicationStopped?.IsCompleted == true;
    }

    private static readonly TimeSpan CompanionLifetime = TimeSpan.FromSeconds(CompanionWire.LifetimeSeconds);
    private readonly ICompanionBeaconPublisher? _companionPublisher;
    private readonly TimeProvider _companionClock;
    private CompanionOffer? _companionOffer;
    private bool _companionPublisherBusy;
    private string? _companionStatusId;
    private string? _companionStatusRequest;
    private Session? _companionStatusSession;
    private CompanionOfferPhase _companionPhase;
    private CompanionFailureReason? _companionFailure;

    public bool CompanionEnabled => _companionPublisher is not null;

    public CompanionOfferStatus GetCompanionStatus(string peerId)
    {
        lock (_gate)
        {
            var connection = _sessions.GetValueOrDefault(peerId);
            var supported = CompanionEnabled && connection?.CompanionSupported == true;
            var selected = supported && connection!.CompanionSelected;
            var allowed = _trust.Devices.GetValueOrDefault(peerId) is { Permissions.Codes: true, CompanionCodeGrant: not null } peer &&
                connection?.CompanionCodeGrantSent == peer.CompanionCodeGrant;
            var phase = _companionStatusId == peerId ? _companionPhase : CompanionOfferPhase.Idle;
            if ((phase == CompanionOfferPhase.Verified && (!selected || !allowed || _companionStatusSession != connection)) ||
                (phase == CompanionOfferPhase.Unavailable && connection is not null && _companionStatusSession != connection))
                phase = CompanionOfferPhase.Idle;
            var failure = phase == CompanionOfferPhase.Unavailable ? _companionFailure : null;
            var canStart = selected && allowed && !_companionPublisherBusy && !_stop.IsCancellationRequested &&
                failure != CompanionFailureReason.PhoneDisconnected;
            var expires = _companionOffer is { } offer && offer.Id == peerId ? offer.Expires : (DateTimeOffset?)null;
            return new(supported, selected, canStart, phase, expires, failure);
        }
    }

    public Task<bool> BeginCompanionOfferAsync(string peerId)
    {
        CompanionOffer offer;
        lock (_gate)
        {
            if (_companionPublisher is null || _stop.IsCancellationRequested || _companionPublisherBusy ||
                _sessions.GetValueOrDefault(peerId) is not { CompanionSupported: true, CompanionSelected: true } session ||
                _trust.Devices.GetValueOrDefault(peerId) is not { Permissions.Codes: true, CompanionCodeGrant: not null } peer ||
                session.CompanionCodeGrantSent != peer.CompanionCodeGrant ||
                (_companionStatusSession == session && _companionFailure == CompanionFailureReason.PhoneDisconnected))
                return Task.FromResult(false);
            var stop = Deadline(CompanionLifetime);
            offer = new(peer, session, stop, _companionClock, IsCurrentCompanionOffer);
            _companionOffer = offer;
            _companionPublisherBusy = true;
            _companionStatusId = peerId;
            _companionStatusRequest = offer.Proof.Service.ToString("D");
            _companionStatusSession = session;
            _companionPhase = CompanionOfferPhase.Starting;
            _companionFailure = null;
            var task = Task.Run(() => PublishCompanionOfferAsync(offer));
            _handlers.Add(task);
            _ = task.ContinueWith(completed => { lock (_gate) _handlers.Remove(completed); }, TaskScheduler.Default);
        }
        Changed?.Invoke();
        return offer.Offered.Task;
    }

    public void CancelCompanionOffer(string peerId) => CancelCompanionForPeer(peerId, null);

    private SavedDevice? CompanionPermission(string id, Session session, string? association)
    {
        lock (_gate)
        {
            if (_sessions.GetValueOrDefault(id) != session ||
                _trust.Devices.GetValueOrDefault(id) is not { } peer || peer.Association != association) return null;
            if (!peer.Permissions.Codes || peer.CompanionCodeGrant is not null) return peer;

            // Older installs can already have enabled code delivery for this pairing.
            // Persist its grant before advertising the companion capability to this session.
            var migrated = peer with { CompanionCodeGrant = Guid.NewGuid().ToString("D") };
            try { _trust.Put(migrated); }
            catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException) { return peer; }
            return migrated;
        }
    }

    private TimeSpan Remaining(CompanionOffer offer) => CompanionLifetime - _companionClock.GetElapsedTime(offer.Started);

    private CompanionOfferPhase TerminalPhase(CompanionOffer offer) => Remaining(offer) <= TimeSpan.Zero
        ? CompanionOfferPhase.Expired : CompanionOfferPhase.Canceled;

    private bool IsCurrentCompanionOffer(CompanionOffer offer)
    {
        lock (_gate)
            return _companionOffer == offer && !_stop.IsCancellationRequested &&
                !offer.Cancellation.IsCancellationRequested && Remaining(offer) > TimeSpan.Zero && !offer.AdvertisementEnded &&
                ReferenceEquals(_sessions.GetValueOrDefault(offer.Id), offer.Session) &&
                offer.Session is { CompanionSupported: true, CompanionSelected: true } &&
                offer.Session.CompanionCodeGrantSent == offer.CodeGrant &&
                _trust.Devices.GetValueOrDefault(offer.Id) is { Permissions.Codes: true } device &&
                device.Association == offer.Association && device.CompanionCodeGrant == offer.CodeGrant;
    }

    private async Task PublishCompanionOfferAsync(CompanionOffer offer)
    {
        var published = false;
        try
        {
            var cancellation = offer.Cancellation;
            await using var beacon = await _companionPublisher!.StartAsync(offer.Proof, cancellation).ConfigureAwait(false);
            published = true;
            var stopped = beacon.Stopped;
            offer.PublicationStopped = stopped;
            if (await SendCompanionOfferAsync(offer).ConfigureAwait(false))
            {
                lock (_gate)
                    if (_companionOffer == offer) _companionPhase = CompanionOfferPhase.Waiting;
                offer.Offered.TrySetResult(true);
                Changed?.Invoke();
                if (await Task.WhenAny(stopped, Task.Delay(Timeout.Infinite, cancellation)).ConfigureAwait(false) != stopped) return;
            }
            if (!stopped.IsCompleted || cancellation.IsCancellationRequested) return;
            await stopped.ConfigureAwait(false);
            FinishCompanionOffer(offer, CompanionOfferPhase.Unavailable, CompanionFailureReason.AdvertisingStopped);
        }
        catch (OperationCanceledException) when (offer.Cancellation.IsCancellationRequested) { }
        catch (CompanionBeaconException error)
        {
            FinishCompanionOffer(offer, CompanionOfferPhase.Unavailable, error.Failure);
        }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException or
                                     InvalidOperationException or NotSupportedException or UnauthorizedAccessException or
                                     TimeoutException or System.Runtime.InteropServices.COMException)
        {
            var failure = error switch
            {
                UnauthorizedAccessException => CompanionFailureReason.AccessDenied,
                NotSupportedException => CompanionFailureReason.BluetoothUnavailable,
                _ => published ? CompanionFailureReason.AdvertisingStopped : CompanionFailureReason.AdvertisingFailed,
            };
            FinishCompanionOffer(offer, CompanionOfferPhase.Unavailable, failure);
        }
        finally
        {
            FinishCompanionOffer(offer, TerminalPhase(offer));
            offer.Proof.Dispose();
            offer.Stop.Dispose();
            lock (_gate) _companionPublisherBusy = false;
            offer.Offered.TrySetResult(false);
            Changed?.Invoke();
        }
    }

    private async Task<bool> SendCompanionOfferAsync(CompanionOffer offer)
    {
        if (offer.AdvertisementEnded) return false;
        var key = offer.Proof.OfferKey();
        if (key is null) return false;
        try
        {
            return await offer.Session.SendIfAsync(() => IsCurrentCompanionOffer(offer) ? new Packet("companionOffer")
            {
                Id = offer.Proof.Service.ToString("D"),
                Value = key,
                Port = Math.Max(1, (int)Remaining(offer).TotalSeconds),
            } : null, offer.Cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (offer.Cancellation.IsCancellationRequested) { return false; }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException)
        {
            FailCompanionConnection(offer);
            return false;
        }
    }

    private void FailCompanionConnection(CompanionOffer offer)
    {
        FinishCompanionOffer(offer, CompanionOfferPhase.Unavailable, CompanionFailureReason.PhoneDisconnected);
        offer.Session.Close();
    }

    private void FinishCompanionOffer(CompanionOffer offer, CompanionOfferPhase phase, CompanionFailureReason? failure = null)
    {
        lock (_gate)
        {
            if (_companionOffer != offer) return;
            if (phase == CompanionOfferPhase.Unavailable && (offer.Cancellation.IsCancellationRequested || Remaining(offer) <= TimeSpan.Zero))
                phase = TerminalPhase(offer);
            _companionOffer = null;
            _companionPhase = phase;
            _companionFailure = phase == CompanionOfferPhase.Unavailable ? failure : null;
        }
        try { offer.Stop.Cancel(); }
        catch (ObjectDisposedException) { }
        if (phase != CompanionOfferPhase.Verified)
            _ = SendCompanionSignalAsync(offer.Session, new Packet("companionCancel") { Id = offer.Proof.Service.ToString("D") });
        Changed?.Invoke();
    }

    private void CancelCompanionForPeer(string peerId, Session? session, bool disconnected = false)
    {
        CompanionOffer? offer;
        bool cleared;
        lock (_gate)
        {
            offer = _companionOffer is { } pending && pending.Id == peerId &&
                    (session is null || ReferenceEquals(session, pending.Session)) ? pending : null;
            cleared = _companionStatusId == peerId && _companionPhase == CompanionOfferPhase.Verified &&
                (session is null || _companionStatusSession == session);
            if (cleared)
            {
                _companionStatusId = null;
                _companionStatusRequest = null;
                _companionStatusSession = null;
                _companionPhase = CompanionOfferPhase.Idle;
                _companionFailure = null;
            }
        }
        if (offer is not null)
        {
            if (disconnected) FinishCompanionOffer(offer, CompanionOfferPhase.Unavailable, CompanionFailureReason.PhoneDisconnected);
            else FinishCompanionOffer(offer, CompanionOfferPhase.Canceled);
        }
        if (cleared) Changed?.Invoke();
    }

    private void CompanionCapabilityChanged(string id, Session session, bool supported, bool selected,
        string? codeGrant = null, bool fromHeartbeat = false)
    {
        bool changed;
        lock (_gate)
        {
            if (!ReferenceEquals(_sessions.GetValueOrDefault(id), session)) return;
            changed = session.CompanionSupported != supported || session.CompanionSelected != (supported && selected);
            session.CompanionSupported = supported;
            session.CompanionSelected = supported && selected;
            if (fromHeartbeat && session.CompanionCodeGrantSent != codeGrant)
            {
                session.CompanionCodeGrantSent = codeGrant;
                changed = true;
            }
        }
        if (!supported || !selected) CancelCompanionForPeer(id, session);
        if (changed) Changed?.Invoke();
    }

    private async Task HandleCompanionDecisionAsync(string id, Session session, Packet packet)
    {
        if (packet.Allow is null || !CompanionWire.IsId(packet.Id) || packet.Name is not null || packet.Port is not null ||
            packet.Open is not null || packet.Value is not null) return;
        CompanionOffer? offer;
        bool rejectedAfterAcknowledgment;
        lock (_gate)
        {
            offer = _companionOffer is { } pending && pending.Id == id && pending.Session == session &&
                    pending.Proof.Service.ToString("D") == packet.Id ? pending : null;
            rejectedAfterAcknowledgment = offer is null && packet.Allow == false &&
                _companionPhase == CompanionOfferPhase.Verified && _companionStatusRequest == packet.Id &&
                _companionStatusId == id && _companionStatusSession == session &&
                _sessions.GetValueOrDefault(id) == session;
            if (rejectedAfterAcknowledgment) _companionPhase = CompanionOfferPhase.Canceled;
        }
        if (rejectedAfterAcknowledgment) Changed?.Invoke();
        if (offer is null) return;
        if (packet.Allow != true || !offer.Proof.Served || !IsCurrentCompanionOffer(offer))
        {
            if (!offer.AdvertisementEnded) FinishCompanionOffer(offer, TerminalPhase(offer));
            return;
        }
        try
        {
            var sent = await session.SendIfAsync(() => IsCurrentCompanionOffer(offer)
                ? new Packet("companionAck") { Id = packet.Id } : null, offer.Cancellation).ConfigureAwait(false);
            if (sent) FinishCompanionOffer(offer, CompanionOfferPhase.Verified);
            else if (!offer.AdvertisementEnded) FinishCompanionOffer(offer, TerminalPhase(offer));
        }
        catch (OperationCanceledException) when (offer.Cancellation.IsCancellationRequested)
        {
            FinishCompanionOffer(offer, TerminalPhase(offer));
        }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException)
        {
            FailCompanionConnection(offer);
        }
    }

    private void RevokeCompanionPermission(string id)
    {
        CancelCompanionForPeer(id, null);
        Session? session;
        lock (_gate) session = _sessions.GetValueOrDefault(id);
        if (session?.CompanionSupported == true)
            _ = SendCompanionSignalAsync(session, new("companionRevoked"));
    }

    private async Task SendCompanionSignalAsync(Session session, Packet packet)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await session.SendAsync(packet, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException) { }
    }
}
