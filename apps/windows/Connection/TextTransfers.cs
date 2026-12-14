using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

namespace LocalBridge.Windows.Connection;

internal static class TransferText
{
    public const string Capability = "text";
    public const int MaxBytes = 32 * 1024;
    public const int MaxFrame = 6 * MaxBytes + 256;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static bool IsValid(string? text)
    {
        if (text is null || text.Length > MaxBytes || string.IsNullOrWhiteSpace(text)) return false;
        try { return Utf8.GetByteCount(text) <= MaxBytes; }
        catch (EncoderFallbackException) { return false; }
    }

    public static Uri? WebLink(string text)
    {
        var value = text.Trim();
        return !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character) || character == '\\') &&
            Uri.TryCreate(value, UriKind.Absolute, out var link) && link.Scheme is "http" or "https" &&
            link.Host.Length > 0 && link.UserInfo.Length == 0 ? link : null;
    }
}

internal sealed record TextTransferRecord(Guid Id, string Peer, string? PeerName, bool Incoming, DateTimeOffset Time,
    string Text, TransferPhase Phase)
{
    public bool Active => Phase == TransferPhase.WaitingForReceiver;
}

internal sealed record TextLink(string Peer, string Association, string? PeerName,
    Func<bool?> ReceivePermission, Action<Packet> Write, Action Close);

internal sealed class TextTransfers : IAsyncDisposable
{
    private sealed record Receipt(Guid Id, string Peer, string Association, string? PeerName, bool Incoming,
        DateTimeOffset Time, string? Text, TransferPhase Phase)
    {
        public bool Pending => Phase == TransferPhase.WaitingForReceiver;
    }

    private readonly string _directory;
    private readonly BlockingCollection<Action> _commands = new(64);
    private readonly Dictionary<(string Peer, string Association, Guid Id, bool Incoming), Receipt> _receipts = new();
    private readonly Dictionary<string, TextLink> _links = new();
    private readonly Dictionary<string, Guid> _offered = new();
    private readonly Task _actor;
    private volatile TextTransferRecord[] _snapshot = [];

    public TextTransfers(string directory)
    {
        _directory = directory;
        Load();
        Publish();
        _actor = Task.Run(() =>
        {
            foreach (var command in _commands.GetConsumingEnumerable()) command();
        });
    }

    public event Action? Changed;
    public event Action<string>? Received;
    public IReadOnlyList<TextTransferRecord> Snapshot => _snapshot;

    public Guid? Send(string peer, string association, string? name, string text)
    {
        if (!TransferText.IsValid(text)) return null;
        var id = Guid.NewGuid();
        var receipt = new Receipt(id, peer, association, name, false, DateTimeOffset.UtcNow, text, TransferPhase.WaitingForReceiver);
        return Post(() =>
        {
            if (!Save(receipt)) receipt = receipt with { Phase = TransferPhase.Failed };
            Put(receipt);
            Publish();
            if (receipt.Pending && _links.TryGetValue(peer, out var link)) Offer(link);
        }) ? id : null;
    }

    public bool Attach(TextLink link) => Post(() =>
    {
        if (link.ReceivePermission() is null) return;
        _links[link.Peer] = link;
        _offered.Remove(link.Peer);
        Offer(link);
    });

    public void Detach(TextLink link) => Post(() =>
    {
        if (_links.GetValueOrDefault(link.Peer) != link) return;
        _links.Remove(link.Peer);
        _offered.Remove(link.Peer);
    });

    public void Forget(string peer, string association) => Post(() =>
    {
        foreach (var receipt in _receipts.Values.Where(item => item.Peer == peer && item.Association == association && item.Pending).ToArray())
        {
            var canceled = receipt with { Phase = TransferPhase.Canceled };
            Save(canceled);
            Put(canceled);
        }
        Publish();
    });

    public void OnPacket(TextLink link, Packet packet)
    {
        if (!Post(() => Handle(link, packet))) link.Close();
    }

    public Task<bool> DeleteRecordAsync(TextTransferRecord record) => HideAsync(item => item.Id == record.Id &&
        item.Peer == record.Peer && item.Incoming == record.Incoming);

    public Task<bool> ClearHistoryAsync() => HideAsync(_ => true);

    private Task<bool> HideAsync(Func<Receipt, bool> select)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
        {
            var saved = true;
            foreach (var receipt in _receipts.Values.Where(item => !item.Pending && item.Text is not null && select(item)).ToArray())
            {
                var hidden = receipt with { Text = null, PeerName = null };
                if (Save(hidden)) Put(hidden);
                else saved = false;
            }
            Publish();
            result.SetResult(saved);
        })) result.SetResult(false);
        return result.Task;
    }

    private bool Post(Action command)
    {
        try { return _commands.TryAdd(command); }
        catch (InvalidOperationException) { return false; }
    }

    private void Offer(TextLink link)
    {
        if (link.ReceivePermission() is null || _offered.ContainsKey(link.Peer)) return;
        var next = _receipts.Values.Where(item => item.Pending && item.Peer == link.Peer && item.Association == link.Association)
            .MinBy(item => item.Time);
        if (next is null) return;
        _offered[link.Peer] = next.Id;
        Write(link, new Packet("text") { Id = next.Id.ToString("D"), Value = next.Text });
    }

    private void Handle(TextLink link, Packet packet)
    {
        if (_links.GetValueOrDefault(link.Peer) != link || link.ReceivePermission() is not { } allowed) return;
        if (!Guid.TryParseExact(packet.Id, "D", out var id) || id == Guid.Empty) { link.Close(); return; }
        if (packet.T == "text")
        {
            if (packet.Value is not { } text || !TransferText.IsValid(text)) { link.Close(); return; }
            if (allowed && !_receipts.ContainsKey((link.Peer, link.Association, id, true)))
            {
                var receipt = new Receipt(id, link.Peer, link.Association, link.PeerName, true,
                    DateTimeOffset.UtcNow, text, TransferPhase.Completed);
                if (!Save(receipt)) { link.Close(); return; }
                Put(receipt);
                Publish();
                Received?.Invoke(text);
            }
            Write(link, new Packet("textAck") { Id = id.ToString("D"), Allow = allowed });
            return;
        }
        if (packet.Allow is not { } accepted) { link.Close(); return; }
        if (!_offered.TryGetValue(link.Peer, out var sent) || sent != id ||
            !_receipts.TryGetValue((link.Peer, link.Association, id, false), out var pending) || !pending.Pending) return;
        var completed = pending with { Phase = accepted ? TransferPhase.Completed : TransferPhase.Rejected };
        if (!Save(completed)) { link.Close(); return; }
        Put(completed);
        _offered.Remove(link.Peer);
        Publish();
        Offer(link);
    }

    private static void Write(TextLink link, Packet packet)
    {
        try { link.Write(packet); }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException) { link.Close(); }
    }

    private void Put(Receipt receipt) => _receipts[(receipt.Peer, receipt.Association, receipt.Id, receipt.Incoming)] = receipt;

    private string PathFor(Receipt receipt) => Path.Combine(_directory,
        $"{(receipt.Incoming ? "in" : "out")}-{receipt.Peer}-{receipt.Association}-{receipt.Id:N}.json");

    private bool Save(Receipt receipt)
    {
        var path = PathFor(receipt);
        try
        {
            Directory.CreateDirectory(_directory);
            using (var file = new FileStream(path + ".new", FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(file, receipt);
                file.Flush(flushToDisk: true);
            }
            File.Move(path + ".new", path, overwrite: true);
            return true;
        }
        catch (Exception error) when (StorageError(error)) { return false; }
    }

    private void Load()
    {
        string[] files;
        try { files = Directory.Exists(_directory) ? Directory.GetFiles(_directory, "*.json") : []; }
        catch (Exception error) when (StorageError(error)) { return; }
        foreach (var path in files)
        {
            try
            {
                var receipt = JsonSerializer.Deserialize<Receipt>(File.ReadAllBytes(path));
                if (receipt is not null && LanWire.IsId(receipt.Peer) && LanWire.IsId(receipt.Association) &&
                    StringComparer.OrdinalIgnoreCase.Equals(path, PathFor(receipt)) &&
                    (receipt.Text is null ? !receipt.Pending : TransferText.IsValid(receipt.Text))) Put(receipt);
            }
            catch (Exception error) when (StorageError(error)) { }
        }
    }

    private static bool StorageError(Exception error) => error is IOException or UnauthorizedAccessException or JsonException;

    private void Publish()
    {
        _snapshot = _receipts.Values.Where(item => item.Text is not null)
            .Select(item => new TextTransferRecord(item.Id, item.Peer, item.PeerName, item.Incoming, item.Time, item.Text!, item.Phase))
            .OrderByDescending(item => item.Time).ToArray();
        Changed?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _commands.CompleteAdding();
        await _actor.ConfigureAwait(false);
        _commands.Dispose();
    }
}
