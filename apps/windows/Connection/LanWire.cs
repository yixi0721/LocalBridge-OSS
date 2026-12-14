using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalBridge.Windows.Connection;

internal sealed record Packet(string T)
{
    public int V { get; init; }
    public string? Id { get; init; }
    public string? Name { get; init; }
    public int? Port { get; init; }
    public bool? Open { get; init; }
    public string? Value { get; init; }
    public bool? Allow { get; init; }
}

internal static class LanWire
{
    public const int DiscoveryPort = 45842;
    public const int HotspotProbePort = 45843;
    public const int MaxDatagram = 512;
    public const int HotspotProbeSize = 320;
    private const int MaxFrame = 4096;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 4
    };

    private static readonly byte[] Probe = MakeHotspotProbe();
    public static ReadOnlySpan<byte> HotspotProbe => Probe;

    public static byte[] Encode(Packet packet) => JsonSerializer.SerializeToUtf8Bytes(packet with { V = 1 }, Json);

    private static byte[] MakeHotspotProbe()
    {
        var probe = new byte[HotspotProbeSize];
        Array.Fill(probe, (byte)' ');
        Encode(new("probe")).CopyTo(probe, 0);
        return probe;
    }

    public static Packet Decode(ReadOnlySpan<byte> data)
    {
        var packet = JsonSerializer.Deserialize<Packet>(data, Json);
        return packet is { V: 1, T.Length: > 0 } ? packet : throw new InvalidDataException("LocalBridge protocol version or message.");
    }

    public static async Task<Packet> ReadAsync(Stream stream, CancellationToken cancellation)
    {
        var message = await ReadActiveAsync(stream, allowFiles: false, cancellation).ConfigureAwait(false);
        return message.Packet!;
    }

    public static async Task<(Packet? Packet, FileFrame? File)> ReadActiveAsync(Stream stream, bool allowFiles,
        CancellationToken cancellation, bool allowText = false)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (allowFiles && length is <= -FileFrame.HeaderSize and >= -FileFrame.MaxLength)
        {
            var file = new byte[-length];
            await stream.ReadExactlyAsync(file, cancellation).ConfigureAwait(false);
            return (null, FileFrame.Decode(file));
        }
        if (length <= 0 || length > (allowText ? TransferText.MaxFrame : MaxFrame))
            throw new InvalidDataException("LocalBridge frame length.");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellation).ConfigureAwait(false);
        var packet = Decode(body);
        if (length > MaxFrame && packet.T != "text") throw new InvalidDataException("LocalBridge frame length.");
        return (packet, null);
    }

    public static async Task WriteAsync(Stream stream, Packet packet, CancellationToken cancellation)
    {
        var body = Encode(packet);
        if (body.Length > (packet.T == "text" ? TransferText.MaxFrame : MaxFrame))
            throw new InvalidDataException("LocalBridge frame length.");
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame.AsSpan(4));
        await stream.WriteAsync(frame, cancellation).ConfigureAwait(false);
    }

    public static string? Name(string? name)
    {
        name = name?.Trim();
        return name is { Length: > 0 and <= 40 } && name.All(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format) ? name : null;
    }

    public static bool IsId(string? value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    public static string Hex(ReadOnlySpan<byte> value) => Convert.ToHexStringLower(value);
    public static string Identity(ReadOnlySpan<byte> certificate) => Hex(SHA256.HashData(certificate));

    public static byte[] PairHash(string label, string server, string client, ReadOnlySpan<byte> first, ReadOnlySpan<byte> second = default)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.ASCII.GetBytes("LocalBridge v1/" + label + "\0"));
        hash.AppendData(Convert.FromHexString(server));
        hash.AppendData(Convert.FromHexString(client));
        hash.AppendData(first);
        hash.AppendData(second);
        return hash.GetHashAndReset();
    }

    public static bool IsSessionEnd(Exception error) => error is IOException or InvalidDataException or SocketException or
        OperationCanceledException or System.Security.Authentication.AuthenticationException or JsonException;
}
