using System.Security.Cryptography;
using System.Text;

namespace LocalBridge.Windows.Connection;

internal interface ICompanionBeaconPublisher
{
    Task<ICompanionBeacon> StartAsync(CompanionProof proof, CancellationToken cancellation);
}

internal interface ICompanionBeacon : IAsyncDisposable
{
    Task Stopped { get; }
}

internal enum CompanionOfferPhase { Idle, Starting, Waiting, Verified, Canceled, Expired, Unavailable }

internal enum CompanionFailureReason
{
    BluetoothUnavailable, BluetoothOff, AccessDenied, ServiceCreationFailed, AdvertisingFailed,
    AdvertisementIncomplete, AdvertisingStopped, PhoneDisconnected,
}

internal sealed class CompanionBeaconException(CompanionFailureReason failure)
    : Exception("The companion Bluetooth service could not advertise.")
{
    public CompanionFailureReason Failure { get; } = failure;
}

internal sealed record CompanionOfferStatus(bool Supported, bool Selected, bool CanStart,
    CompanionOfferPhase Phase, DateTimeOffset? ExpiresAt = null, CompanionFailureReason? Failure = null);

internal static class CompanionWire
{
    public const string Capability = "companion-v1";
    public const int LifetimeSeconds = 60;
    public static readonly Guid Challenge = new("4b87b1fa-e14c-47e0-a6e5-31afcd8dd701");
    public static readonly Guid Response = new("4b87b1fa-e14c-47e0-a6e5-31afcd8dd702");

    public static bool IsId(string? id) =>
        Guid.TryParseExact(id, "D", out var parsed) && id == parsed.ToString("D");

    public static byte[] Tag(byte[] secret, Guid service, string label, ReadOnlySpan<byte> nonce, int size)
    {
        var prefix = Encoding.ASCII.GetBytes($"LocalBridge companion/v1/{label}:{service:D}\0");
        var input = new byte[prefix.Length + nonce.Length];
        prefix.CopyTo(input, 0);
        nonce.CopyTo(input.AsSpan(prefix.Length));
        return HMACSHA256.HashData(secret, input)[..size];
    }
}

// The per-offer key travels only over the authenticated LAN session.
internal sealed class CompanionProof(Guid service, byte[] secret, Func<bool> isCurrent) : IDisposable
{
    private readonly object _gate = new();
    private string? _client;
    private byte[]? _response;
    private bool _consumed;
    private bool _disposed;

    public Guid Service { get; } = service;
    public bool Served { get { lock (_gate) return _consumed; } }

    public string? OfferKey()
    {
        lock (_gate) return _disposed ? null : Convert.ToBase64String(secret);
    }

    public bool AcceptChallenge(string client, ReadOnlySpan<byte> value)
    {
        if (value.Length != 20 || !isCurrent()) return false;
        lock (_gate)
        {
            if (_disposed || _client is not null || _consumed) return false;
            var nonce = value[..8];
            var expected = CompanionWire.Tag(secret, Service, "challenge", nonce, 12);
            if (!CryptographicOperations.FixedTimeEquals(value[8..], expected)) return false;
            _response = CompanionWire.Tag(secret, Service, "response", nonce, 16);
            _client = client;
            return true;
        }
    }

    public byte[]? TakeResponse(string client)
    {
        if (!isCurrent()) return null;
        lock (_gate)
        {
            if (_disposed || _consumed || client != _client || _response is null) return null;
            _consumed = true;
            var response = _response;
            _response = null;
            return response;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            CryptographicOperations.ZeroMemory(secret);
            if (_response is not null) CryptographicOperations.ZeroMemory(_response);
            _response = null;
        }
    }
}
