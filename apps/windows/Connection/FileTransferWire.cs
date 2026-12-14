using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalBridge.Windows.Connection;

internal enum FileCommand : byte
{
    Offer = 1, Request, Data, Waiting, Paused, Blocked, Saving, Done, Rejected, Abort, Failed, SenderPaused, Canceled, SenderFailed
}

internal sealed record FileFrame(FileCommand Command, Guid Id, byte[] Body)
{
    public const int HeaderSize = 17;
    public const int CursorSize = 12;
    public const int ChunkSize = 256 * 1024;
    public const int MaxManifest = 2 * 1024 * 1024;
    public const int MaxLength = HeaderSize + MaxManifest;

    public FileFrame(FileCommand command, Guid id) : this(command, id, []) { }

    public static FileFrame Decode(byte[] frame)
    {
        if (frame.Length < HeaderSize) throw new InvalidDataException("File frame header.");
        var command = (FileCommand)frame[0];
        var id = new Guid(frame.AsSpan(1, 16), bigEndian: true);
        var length = frame.Length - HeaderSize;
        var validLength = command switch
        {
            FileCommand.Offer => length is > 0 and <= MaxManifest,
            FileCommand.Request => length == CursorSize,
            FileCommand.Data => length is > CursorSize and <= CursorSize + ChunkSize,
            >= FileCommand.Waiting and <= FileCommand.SenderFailed => length == 0,
            _ => false
        };
        if (id == Guid.Empty || !validLength) throw new InvalidDataException("File frame contents.");
        return new(command, id, frame[HeaderSize..]);
    }

    public byte[] Encode()
    {
        var frame = new byte[4 + HeaderSize + Body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, -(HeaderSize + Body.Length));
        frame[4] = (byte)Command;
        Id.TryWriteBytes(frame.AsSpan(5), bigEndian: true, out _);
        Body.CopyTo(frame.AsSpan(4 + HeaderSize));
        return frame;
    }

    public (int Index, long Offset) Cursor => (BinaryPrimitives.ReadInt32BigEndian(Body),
        BinaryPrimitives.ReadInt64BigEndian(Body.AsSpan(4)));

    public static FileFrame WithCursor(FileCommand command, Guid id, int index, long offset, int dataLength = 0)
    {
        var body = new byte[CursorSize + dataLength];
        BinaryPrimitives.WriteInt32BigEndian(body, index);
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(4), offset);
        return new(command, id, body);
    }
}

internal sealed record TransferEntry(int Parent, string Name, long Size, string? Hash = null)
{
    public bool IsDirectory => Size == -1;
    public bool IsPhoto => Parent == -1 && !IsDirectory && FileManifest.IsPhoto(Name);
}

internal static class FileManifest
{
    public const int MaxItems = 8192;
    public const int MaxDepth = 64;
    private const int MaxNameBytes = 230;
    private static readonly HashSet<string> Photos = new(StringComparer.OrdinalIgnoreCase)
        { ".jpg", ".jpeg", ".jfif", ".png", ".apng", ".heic", ".heif", ".webp", ".gif", ".bmp", ".tif", ".tiff", ".avif", ".dng", ".jxl" };
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase)
        { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9", "COM¹", "COM²", "COM³",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9", "LPT¹", "LPT²", "LPT³" };
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        IgnoreReadOnlyProperties = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        NumberHandling = JsonNumberHandling.Strict,
        MaxDepth = 4
    };

    public static bool IsPhoto(string name) => Photos.Contains(Path.GetExtension(name));

    public static string PortableName(string name)
    {
        var safe = new StringBuilder();
        var bytes = 0;
        foreach (var rune in name.EnumerateRunes())
        {
            var allowed = !Rune.IsControl(rune) && !(rune.IsAscii && "<>:\"/\\|?*".Contains((char)rune.Value));
            bytes += allowed ? rune.Utf8SequenceLength : 1;
            if (bytes > MaxNameBytes) break;
            safe.Append(allowed ? rune.ToString() : "_");
        }
        var result = safe.ToString().TrimEnd(' ', '.');
        if (result.Length == 0) return "_";
        var stem = result.Split('.', 2)[0].TrimEnd(' ');
        return Reserved.Contains(stem) ? PortableName("_" + result) : result;
    }

    public static string NumberedName(string name, int number, bool directory)
    {
        var extension = directory ? "" : Path.GetExtension(name);
        return $"{name[..(name.Length - extension.Length)]} ({number}){extension}";
    }

    public static byte[] Encode(TransferEntry[] entries)
    {
        Validate(entries);
        var payload = JsonSerializer.SerializeToUtf8Bytes(entries, Wire);
        if (payload.Length > FileFrame.MaxManifest) throw new InvalidDataException("File manifest length.");
        return payload;
    }

    public static TransferEntry[] Decode(byte[] payload)
    {
        var entries = JsonSerializer.Deserialize<TransferEntry[]>(payload, Wire) ?? throw new InvalidDataException("File manifest.");
        Validate(entries);
        return entries;
    }

    public static void Validate(TransferEntry[] entries)
    {
        if (entries.Length is 0 or > MaxItems) throw new InvalidDataException("File manifest item count.");
        var depths = new int[entries.Length];
        long sum = 0;
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            if (entry is null || entry.Parent < -1 || entry.Parent >= index ||
                entry.Parent >= 0 && !entries[entry.Parent].IsDirectory || string.IsNullOrEmpty(entry.Name) ||
                entry.Name != PortableName(entry.Name) || entry.Size < -1 ||
                (entry.IsDirectory ? entry.Hash is not null : !LanWire.IsId(entry.Hash)))
                throw new InvalidDataException("File manifest item.");
            depths[index] = entry.Parent < 0 ? 0 : depths[entry.Parent] + 1;
            if (depths[index] >= MaxDepth || long.MaxValue - sum < entry.Size) throw new InvalidDataException("File manifest limits.");
            sum += Math.Max(0, entry.Size);
        }
    }
}
