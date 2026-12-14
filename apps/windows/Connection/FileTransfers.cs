using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;

namespace LocalBridge.Windows.Connection;

internal enum TransferPhase
{
    Preparing, Queued, Reconnecting, AwaitingApproval, WaitingForReceiver, Transferring, Paused, RemotePaused,
    DirectoryUnavailable, RemoteDirectoryUnavailable, Saving, Completed, Rejected, Canceled, Failed
}

internal sealed record FileTransferView(Guid Id, string Peer, bool Incoming, string Name, int Items,
    long Bytes, long Total, double BytesPerSecond, TransferPhase Phase, string? Location);

internal sealed record FileTransferRecord(Guid Id, string Peer, string? PeerName, bool Incoming, DateTimeOffset Time,
    TransferPhase Phase, long Size, string? Location, TransferEntry[] Entries, FilePlace[]? Places)
{
    public bool CanResend => Entries.Length > 0 && Places?.Length == Entries.Length &&
        Places.All(place => !string.IsNullOrEmpty(place?.Item));
}

internal sealed record FileLink(string Peer, string Association, string? PeerName,
    Func<DevicePermissions?> Permissions, Action<FileFrame> Write, Action Close);

internal sealed class FileTransfers : IAsyncDisposable
{
    private sealed record Journal(Guid Id, string Peer, string Association, bool Incoming, DateTimeOffset Created,
        TransferEntry[] Entries, bool Approved = false, bool Paused = false, string? Temporary = null,
        TransferPhase? Result = null, string? Location = null, bool AbortAcknowledged = false,
        string? PeerName = null, DateTimeOffset? Finished = null, FilePlace[]? Places = null, bool HistoryHidden = false);

    private sealed class Job(Journal state, string directory, TransferPhase phase)
    {
        public Journal State = state;
        public readonly string Directory = directory;
        public TransferPhase Phase = phase;
        public long[] Offsets = OffsetsFor(state.Entries);
        public long Total => Offsets[^1];
        public long Bytes;
        public int Index;
        public long SampleTime;
        public long SampleBytes;
        public double Speed;
        public (int Index, long Offset)? Outstanding;
        public string?[]? Targets;
        public CancellationTokenSource? Work;
        public bool SenderPaused;
        public FileLink? OfferedOn;
    }

    private readonly string _directory;
    private readonly WindowsReceiveStorage _storage;
    private readonly BlockingCollection<Action> _commands = new(64);
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _saving = new(1);
    private readonly ConcurrentDictionary<Task, byte> _workers = new();
    private readonly Dictionary<(Guid Id, bool Incoming), Job> _jobs = new();
    private readonly Dictionary<string, FileLink> _links = new();
    private readonly Task _actor;
    private volatile FileTransferView[] _snapshot = [];
    private volatile FileTransferRecord[] _history = [];
    private long _lastUpdate;

    public event Action? Changed;
    public IReadOnlyList<FileTransferView> Snapshot => _snapshot;
    public IReadOnlyList<FileTransferRecord> History => _history;

    public FileTransfers(string directory, Func<bool, ReceiveTarget> target)
    {
        _directory = directory;
        _storage = new(target);
        Load();
        PublishHistory();
        Publish();
        _actor = Task.Run(() =>
        {
            foreach (var command in _commands.GetConsumingEnumerable()) command();
        });
    }

    public Guid? Send(string peer, string association, string[] paths, string? peerName = null)
    {
        if (paths.Length is 0 or > FileManifest.MaxItems) return null;
        return Queue(peer, association, peerName, (directory, stop) => FileTransferStorage.Stage(directory, paths, stop));
    }

    public Guid? Resend(Guid id, bool incoming, string peer, string association, string? peerName)
    {
        var record = History.FirstOrDefault(item => item.Id == id && item.Incoming == incoming && item.Peer == peer);
        return record is { CanResend: true } ?
            Queue(peer, association, peerName, (directory, stop) => FileTransferStorage.Restage(directory, record, stop)) : null;
    }

    private Guid? Queue(string peer, string association, string? peerName,
        Func<string, CancellationToken, StagedFiles> stage)
    {
        var id = Guid.NewGuid();
        return Post(() => Stage(id, peer, association, peerName, stage)) ? id : null;
    }

    public Task<bool> DeleteRecordAsync(Guid id, bool incoming) => HideHistoryAsync(job => job.State.Id == id && job.State.Incoming == incoming);

    public Task<bool> ClearHistoryAsync() => HideHistoryAsync(_ => true);

    private Task<bool> HideHistoryAsync(Func<Job, bool> select)
    {
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
        {
            var saved = true;
            foreach (var job in _jobs.Values.Where(job => job.State.Result is not null && !job.State.HistoryHidden && select(job)))
            {
                saved &= Update(job, job.State with
                {
                    HistoryHidden = true, Entries = [], Location = null, Places = null, PeerName = null, Temporary = null
                });
            }
            PublishHistory();
            Publish();
            result.SetResult(saved);
        })) result.SetResult(false);
        return result.Task;
    }

    public bool Approve(Guid id, bool accept) => Post(() =>
    {
        if (Find(id, true) is not { Phase: TransferPhase.AwaitingApproval } job) return;
        if (accept && Link(job)?.Permissions()?.Files != false)
        {
            if (Update(job, job.State with { Approved = true })) Advance(job);
        }
        else Complete(job, TransferPhase.Rejected);
    });

    public bool Pause(Guid id) => Post(() =>
    {
        if (FindActive(id) is not { } job || job.Phase is not (TransferPhase.Transferring or TransferPhase.Reconnecting)) return;
        if (job.State.Incoming && !job.State.Approved) return;
        if (!Update(job, job.State with { Paused = true })) return;
        SetPhase(job, TransferPhase.Paused);
        Send(job, job.State.Incoming ? FileCommand.Paused : FileCommand.SenderPaused);
    });

    public bool Resume(Guid id, string? temporary = null) => Post(() =>
    {
        if (FindActive(id) is not { } job || job.Phase is not (TransferPhase.Paused or TransferPhase.DirectoryUnavailable)) return;
        if (temporary is not null && (!job.State.Incoming || !Path.IsPathFullyQualified(temporary))) return;
        var directory = job.Phase == TransferPhase.DirectoryUnavailable ? temporary : temporary ?? job.State.Temporary;
        if (!Update(job, job.State with { Paused = false, Temporary = directory })) return;
        if (job.State.Incoming)
        {
            job.Targets = null;
            Advance(job);
        }
        else { job.OfferedOn = null; Offer(job); }
    });

    public bool Cancel(Guid id) => Post(() =>
    {
        if (FindActive(id) is { } job) Complete(job, TransferPhase.Canceled);
    });

    public void Attach(FileLink link) => Post(() =>
    {
        if (link.Permissions() is null) return;
        if (_links.TryGetValue(link.Peer, out var previous)) Disconnect(previous);
        _links[link.Peer] = link;
        foreach (var job in Jobs(link).Where(job => !job.State.Incoming))
        {
            if (job.State.Result == TransferPhase.Canceled && !job.State.AbortAcknowledged) Send(job, FileCommand.Abort);
            else if (job.State.Result is null && job.Work is null) Offer(job);
        }
    });

    public void Detach(FileLink link) => Post(() => Disconnect(link));

    public void OnFrame(FileLink link, FileFrame frame)
    {
        if (!Post(() => Handle(link, frame))) link.Close();
    }

    public void DenyIncoming(string peer) => Post(() =>
    {
        foreach (var job in _jobs.Values.Where(job => job.State.Peer == peer && job.State.Incoming && job.State.Result is null))
            Complete(job, TransferPhase.Rejected);
    });

    public void Forget(string peer, string association) => Post(() =>
    {
        foreach (var job in _jobs.Values.Where(job => job.State.Peer == peer && job.State.Association == association && job.State.Result is null))
            Complete(job, TransferPhase.Canceled, acknowledge: true);
    });

    private bool Post(Action command)
    {
        if (_stop.IsCancellationRequested) return false;
        try { return _commands.TryAdd(command); }
        catch (InvalidOperationException) { return false; }
    }

    private void Stage(Guid id, string peer, string association, string? peerName,
        Func<string, CancellationToken, StagedFiles> stage)
    {
        var state = new Journal(id, peer, association, false, DateTimeOffset.UtcNow, [], PeerName: peerName);
        var job = new Job(state, JobDirectory(state), TransferPhase.Preparing);
        _jobs.Add((id, false), job);
        Publish();
        StartWork(job, stop =>
        {
            Directory.CreateDirectory(job.Directory);
            var files = stage(job.Directory, stop);
            FileManifest.Encode(files.Entries);
            return files;
        }, (files, error) =>
        {
            if (error is not null || files is null) { Complete(job, TransferPhase.Failed); return; }
            job.Offsets = OffsetsFor(files.Entries);
            if (Update(job, job.State with { Entries = files.Entries, Places = files.Places })) Offer(job);
        });
    }

    private void Offer(Job job)
    {
        if (NextOutgoing(job.State) != job) { SetPhase(job, TransferPhase.Queued); return; }
        if (job.State.Paused) { SetPhase(job, TransferPhase.Paused); return; }
        if (Link(job) is not { } link) { SetPhase(job, TransferPhase.Reconnecting); return; }
        if (link.Permissions() is null) { SetPhase(job, TransferPhase.Reconnecting); return; }
        if (job.OfferedOn == link) return;
        job.OfferedOn = link;
        Send(link, new(FileCommand.Offer, job.State.Id, FileManifest.Encode(job.State.Entries)));
        SetPhase(job, TransferPhase.WaitingForReceiver);
    }

    private void Handle(FileLink link, FileFrame frame)
    {
        if (!_links.TryGetValue(link.Peer, out var current) || !ReferenceEquals(link, current) || link.Permissions() is null) return;
        var incoming = frame.Command is FileCommand.Offer or FileCommand.Data or FileCommand.Abort or FileCommand.SenderPaused or FileCommand.SenderFailed;
        var job = Find(frame.Id, incoming);
        if (job is not null && (job.State.Peer != link.Peer || job.State.Association != link.Association)) return;
        try
        {
            if (frame.Command == FileCommand.Offer) { ReceiveOffer(link, frame, job); return; }
            if (job is null)
            {
                if (frame.Command == FileCommand.Abort) Send(link, new(FileCommand.Canceled, frame.Id));
                return;
            }
            if (job.State.Result is { } terminal)
            {
                if (frame.Command == FileCommand.Abort) Send(job, ResultCommand(terminal));
                if (frame.Command is FileCommand.Canceled or FileCommand.Done or FileCommand.Rejected or FileCommand.Failed && terminal == TransferPhase.Canceled)
                    Update(job, job.State with { AbortAcknowledged = true });
                return;
            }
            if (incoming && frame.Command != FileCommand.Abort)
            {
                var permissions = link.Permissions();
                if (permissions is null) return;
                if (!permissions.Files) { Complete(job, TransferPhase.Rejected); return; }
            }
            switch (frame.Command)
            {
                case FileCommand.Request: SendChunk(job, frame); break;
                case FileCommand.Data: ReceiveChunk(job, frame); break;
                case FileCommand.Waiting: SetPhase(job, TransferPhase.WaitingForReceiver); break;
                case FileCommand.Paused: SetPhase(job, TransferPhase.RemotePaused); break;
                case FileCommand.Blocked: SetPhase(job, TransferPhase.RemoteDirectoryUnavailable); break;
                case FileCommand.Saving: Measure(job, job.Total); SetPhase(job, TransferPhase.Saving); break;
                case FileCommand.Done: Complete(job, TransferPhase.Completed); break;
                case FileCommand.Rejected: Complete(job, TransferPhase.Rejected); break;
                case FileCommand.Canceled: Complete(job, TransferPhase.Canceled, acknowledge: true); break;
                case FileCommand.Abort: Complete(job, TransferPhase.Canceled); break;
                case FileCommand.Failed or FileCommand.SenderFailed: Complete(job, TransferPhase.Failed, notify: false); break;
                case FileCommand.SenderPaused:
                    job.SenderPaused = true;
                    job.Outstanding = null;
                    if (job.State.Approved && job.Work is null) SetPhase(job, TransferPhase.RemotePaused);
                    break;
            }
        }
        catch (Exception error) when (StorageError(error))
        {
            Send(link, new(incoming ? FileCommand.Failed : FileCommand.SenderFailed, frame.Id));
            if (job is not null) Complete(job, TransferPhase.Failed, notify: false);
        }
    }

    private void ReceiveOffer(FileLink link, FileFrame frame, Job? job)
    {
        var permissions = link.Permissions();
        if (permissions is null) return;
        if (!permissions.Files)
        {
            if (job is not null && job.State.Result is null) Complete(job, TransferPhase.Rejected);
            else Send(link, new(FileCommand.Rejected, frame.Id));
            return;
        }
        if (job?.State.Result is { } result) { Send(job, ResultCommand(result)); return; }
        var manifest = FileManifest.Decode(frame.Body);
        if (job is null)
        {
            if (Jobs(link).Any(item => item.State.Incoming && item.State.Result is null))
            {
                Send(link, new(FileCommand.Rejected, frame.Id));
                return;
            }
            var state = new Journal(frame.Id, link.Peer, link.Association, true, DateTimeOffset.UtcNow, manifest,
                permissions.AutoReceive, PeerName: link.PeerName);
            job = new(state, JobDirectory(state), TransferPhase.AwaitingApproval);
            Save(job, state);
            _jobs.Add((frame.Id, true), job);
            if (!state.Approved) Publish();
        }
        else if (!job.State.Entries.SequenceEqual(manifest)) throw new InvalidDataException("File manifest changed.");
        job.SenderPaused = false;
        ContinueIncoming(job);
    }

    private void Advance(Job job)
    {
        try { ContinueIncoming(job); }
        catch (Exception error) when (StorageError(error)) { Complete(job, TransferPhase.Failed); }
    }

    private void ContinueIncoming(Job job)
    {
        if (!job.State.Approved) { SetPhase(job, TransferPhase.AwaitingApproval); Send(job, FileCommand.Waiting); return; }
        if (job.State.Paused) { SetPhase(job, TransferPhase.Paused); Send(job, FileCommand.Paused); return; }
        if (job.Work is not null) { Send(job, FileCommand.Saving); return; }
        var link = Link(job);
        var permissions = link?.Permissions();
        if (permissions is { Files: false }) { Complete(job, TransferPhase.Rejected); return; }
        if (job.SenderPaused) { SetPhase(job, TransferPhase.RemotePaused); return; }
        if (job.Targets is null)
        {
            try { job.Targets = _storage.Prepare(job.State.Entries, job.State.Temporary); }
            catch (Exception error) when (StorageError(error)) { Blocked(job); return; }
        }
        if (job.Outstanding is not null) return;

        while (job.Index < job.State.Entries.Length)
        {
            var entry = job.State.Entries[job.Index];
            if (!entry.IsDirectory)
            {
                var path = FileTransferStorage.Part(job.Directory, job.Index);
                var part = new FileInfo(path);
                var offset = part.Exists ? part.Length : 0;
                if (offset > entry.Size) { Complete(job, TransferPhase.Failed); return; }
                if (entry.Size == 0 && !part.Exists) using (File.Create(path)) { }
                if (offset < entry.Size)
                {
                    Measure(job, job.Offsets[job.Index] + offset);
                    if (link is null || permissions is null) { SetPhase(job, TransferPhase.Reconnecting); return; }
                    job.Outstanding = (job.Index, offset);
                    SetPhase(job, TransferPhase.Transferring);
                    Send(link, FileFrame.WithCursor(FileCommand.Request, job.State.Id, job.Index, offset));
                    return;
                }
            }
            job.Index++;
        }
        Commit(job);
    }

    private void SendChunk(Job job, FileFrame frame)
    {
        if (job.State.Paused) { Send(job, FileCommand.SenderPaused); return; }
        var (index, offset) = frame.Cursor;
        if (index < 0 || index >= job.State.Entries.Length || offset < 0 || offset >= job.State.Entries[index].Size)
            throw new InvalidDataException("Invalid file request.");
        var length = (int)Math.Min(FileFrame.ChunkSize, job.State.Entries[index].Size - offset);
        var packet = FileFrame.WithCursor(FileCommand.Data, frame.Id, index, offset, length);
        using (var file = File.OpenRead(FileTransferStorage.Part(job.Directory, index)))
        {
            file.Position = offset;
            file.ReadExactly(packet.Body.AsSpan(FileFrame.CursorSize));
        }
        Measure(job, job.Offsets[index] + offset);
        SetPhase(job, TransferPhase.Transferring);
        if (Link(job) is { } link) Send(link, packet);
    }

    private void ReceiveChunk(Job job, FileFrame frame)
    {
        if (job.Outstanding != frame.Cursor) return;
        var (index, offset) = frame.Cursor;
        var expected = Math.Min(FileFrame.ChunkSize, job.State.Entries[index].Size - offset);
        if (frame.Body.Length - FileFrame.CursorSize != expected) throw new InvalidDataException("Invalid file chunk.");
        job.Outstanding = null;
        using (var part = new FileStream(FileTransferStorage.Part(job.Directory, index), FileMode.OpenOrCreate, FileAccess.Write))
        {
            if (part.Length != offset) throw new InvalidDataException("Invalid file offset.");
            part.Position = offset;
            part.Write(frame.Body.AsSpan(FileFrame.CursorSize));
        }
        Measure(job, job.Offsets[index] + offset + expected);
        ContinueIncoming(job);
    }

    private void Commit(Job job)
    {
        Measure(job, job.Total);
        SetPhase(job, TransferPhase.Saving);
        Send(job, FileCommand.Saving);
        var state = job.State;
        var roots = job.Targets!;
        StartWork(job, stop =>
        {
            FileTransferStorage.Verify(job.Directory, state.Entries, stop);
            _saving.Wait(stop);
            try { return _storage.Save(job.Directory, state.Entries, roots, stop); }
            finally { _saving.Release(); }
        }, (places, error) =>
        {
            if (error is InvalidDataException) Complete(job, TransferPhase.Failed);
            else if (error is not null) Blocked(job);
            else Complete(job, TransferPhase.Completed, places);
        });
    }

    private void Blocked(Job job)
    {
        job.Targets = null;
        SetPhase(job, TransferPhase.DirectoryUnavailable);
        Send(job, FileCommand.Blocked);
    }

    private void Disconnect(FileLink link)
    {
        if (!_links.TryGetValue(link.Peer, out var current) || !ReferenceEquals(current, link)) return;
        _links.Remove(link.Peer);
        foreach (var job in Jobs(link).Where(job => job.State.Result is null))
        {
            job.Outstanding = null;
            if (job.Phase is TransferPhase.Transferring or TransferPhase.WaitingForReceiver or TransferPhase.RemotePaused or TransferPhase.RemoteDirectoryUnavailable ||
                !job.State.Incoming && job.Phase == TransferPhase.Saving)
                SetPhase(job, TransferPhase.Reconnecting);
        }
    }

    private IEnumerable<Job> Jobs(FileLink link) => _jobs.Values.Where(job => job.State.Peer == link.Peer && job.State.Association == link.Association);
    private Job? NextOutgoing(Journal state) => _jobs.Values.Where(job => !job.State.Incoming && job.State.Result is null &&
        job.State.Peer == state.Peer && job.State.Association == state.Association).MinBy(job => job.State.Created);
    private Job? Find(Guid id, bool incoming) => _jobs.GetValueOrDefault((id, incoming));
    private Job? FindActive(Guid id) => (Find(id, true) ?? Find(id, false)) is { State.Result: null } job ? job : null;

    private FileLink? Link(Job job) => _links.TryGetValue(job.State.Peer, out var link) &&
        link.Association == job.State.Association ? link : null;

    private void Send(Job job, FileCommand command)
    {
        if (Link(job) is { } link) Send(link, new(command, job.State.Id));
    }

    private static void Send(FileLink link, FileFrame frame)
    {
        try { link.Write(frame); }
        catch (Exception error) when (LanWire.IsSessionEnd(error) || error is ObjectDisposedException) { link.Close(); }
    }

    private void Complete(Job job, TransferPhase result, FilePlace[]? places = null, bool acknowledge = false, bool notify = true)
    {
        if (job.State.Result is not null) return;
        job.Work?.Cancel();
        job.Outstanding = null;
        var state = job.State with
        {
            Result = result, Finished = DateTimeOffset.UtcNow, Location = places?.FirstOrDefault()?.Directory,
            Places = places ?? job.State.Places, AbortAcknowledged = acknowledge
        };
        try { Save(job, state); }
        catch (Exception error) when (StorageError(error))
        {
            if (result == TransferPhase.Completed && job.State.Incoming) { Blocked(job); return; }
        }
        job.State = state;
        if (result == TransferPhase.Completed) Measure(job, job.Total);
        if (job.Work is null) DeleteParts(job.Directory);
        PublishHistory();
        SetPhase(job, result);
        if (notify && job.State.Incoming) Send(job, ResultCommand(result));
        if (!job.State.Incoming)
        {
            if (notify && result == TransferPhase.Canceled && !acknowledge) Send(job, FileCommand.Abort);
            if (NextOutgoing(state) is { Work: null } next) Offer(next);
        }
    }

    private static FileCommand ResultCommand(TransferPhase phase) => phase switch
    {
        TransferPhase.Completed => FileCommand.Done,
        TransferPhase.Rejected => FileCommand.Rejected,
        TransferPhase.Canceled => FileCommand.Canceled,
        _ => FileCommand.Failed
    };

    private void StartWork<T>(Job job, Func<CancellationToken, T> run, Action<T?, Exception?> finished) where T : class
    {
        var token = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        job.Work = token;
        var worker = Task.Run(() =>
        {
            T? value = null;
            Exception? failure = null;
            try { value = run(token.Token); }
            catch (Exception error) when (StorageError(error) || error is OperationCanceledException) { failure = error; }
            if (!Post(() =>
            {
                job.Work = null;
                token.Dispose();
                if (job.State.Result is null) finished(value, failure);
                else DeleteParts(job.Directory);
            })) token.Dispose();
        });
        _workers.TryAdd(worker, 0);
        _ = worker.ContinueWith(task => _workers.TryRemove(task, out _), TaskScheduler.Default);
    }

    private void Load()
    {
        if (!Directory.Exists(_directory)) return;
        foreach (var path in Directory.EnumerateDirectories(_directory))
        {
            var name = Path.GetFileName(path);
            if (name.Length is not (35 or 36) || !Guid.TryParseExact(name[(name.IndexOf('-') + 1)..], "N", out _) ||
                !(name.StartsWith("in-", StringComparison.Ordinal) || name.StartsWith("out-", StringComparison.Ordinal)) ||
                File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) continue;
            try
            {
                var journal = Path.Combine(path, "state.json");
                if (!File.Exists(journal)) { DeleteJournal(path); continue; }
                var state = JsonSerializer.Deserialize<Journal>(File.ReadAllText(journal));
                if (state is null || !LanWire.IsId(state.Peer) || !LanWire.IsId(state.Association) ||
                    !string.Equals(path, JobDirectory(state), StringComparison.OrdinalIgnoreCase)) continue;
                if (state.Result is null) FileManifest.Validate(state.Entries);
                var phase = state.Result ?? (state.Paused ? TransferPhase.Paused : state.Incoming && !state.Approved ?
                    TransferPhase.AwaitingApproval : TransferPhase.Reconnecting);
                var job = new Job(state, path, phase);
                if (phase == TransferPhase.Completed) job.Bytes = job.Total;
                _jobs.TryAdd((state.Id, state.Incoming), job);
                if (state.Result is not null) DeleteParts(path);
            }
            catch (Exception error) when (StorageError(error)) { }
        }
    }

    private string JobDirectory(Journal state) => Path.Combine(_directory, $"{(state.Incoming ? "in" : "out")}-{state.Id:N}");

    private bool Update(Job job, Journal state)
    {
        try { Save(job, state); job.State = state; return true; }
        catch (Exception error) when (StorageError(error)) { Complete(job, TransferPhase.Failed); return false; }
    }

    private static void Save(Job job, Journal state)
    {
        Directory.CreateDirectory(job.Directory);
        var temporary = Path.Combine(job.Directory, "state.new");
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write))
        {
            JsonSerializer.Serialize(file, state);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, Path.Combine(job.Directory, "state.json"), overwrite: true);
    }

    private static void DeleteParts(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            foreach (var part in Directory.EnumerateFiles(path, "*.part")) File.Delete(part);
        }
        catch (Exception error) when (StorageError(error)) { }
    }

    private static void DeleteJournal(string path)
    {
        DeleteParts(path);
        File.Delete(Path.Combine(path, "state.new"));
        File.Delete(Path.Combine(path, "state.json"));
        if (!Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
    }

    private static bool StorageError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException;

    private static long[] OffsetsFor(TransferEntry[] entries)
    {
        var offsets = new long[entries.Length + 1];
        for (var index = 0; index < entries.Length; index++) offsets[index + 1] = offsets[index] + Math.Max(0, entries[index].Size);
        return offsets;
    }

    private void Measure(Job job, long bytes)
    {
        var now = Environment.TickCount64;
        if (job.SampleTime == 0 || bytes < job.SampleBytes) { job.SampleTime = now; job.SampleBytes = bytes; job.Speed = 0; }
        else if (now - job.SampleTime >= 250)
        {
            job.Speed = (bytes - job.SampleBytes) * 1000.0 / (now - job.SampleTime);
            job.SampleTime = now;
            job.SampleBytes = bytes;
        }
        job.Bytes = bytes;
    }

    private void SetPhase(Job job, TransferPhase phase)
    {
        if (job.State.Result is null && job.State.Paused) phase = TransferPhase.Paused;
        var immediate = job.Phase != phase;
        job.Phase = phase;
        if (phase != TransferPhase.Transferring) { job.SampleTime = 0; job.Speed = 0; }
        if (immediate || Environment.TickCount64 - _lastUpdate >= 150) Publish();
    }

    private void Publish()
    {
        _lastUpdate = Environment.TickCount64;
        var active = _jobs.Values.Where(job => job.State.Result is null).OrderByDescending(job => job.State.Created);
        var recent = _jobs.Values.Where(job => job.State.Result is not null && !job.State.HistoryHidden)
            .OrderByDescending(job => job.State.Finished ?? job.State.Created).Take(32);
        _snapshot = active.Concat(recent).Select(job => new FileTransferView(job.State.Id, job.State.Peer, job.State.Incoming,
                job.State.Entries.FirstOrDefault()?.Name ?? "", job.State.Entries.Length, job.Bytes, job.Total,
                job.Speed, job.Phase, job.State.Location)).ToArray();
        Changed?.Invoke();
    }

    private void PublishHistory()
    {
        _history = _jobs.Values.Where(job => job.State.Result is not null && !job.State.HistoryHidden)
            .Select(job => new FileTransferRecord(job.State.Id, job.State.Peer, job.State.PeerName, job.State.Incoming,
                job.State.Finished ?? job.State.Created, job.State.Result!.Value, job.Total, job.State.Location,
                job.State.Entries, job.State.Places))
            .OrderByDescending(record => record.Time).ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _commands.CompleteAdding();
        await _actor.ConfigureAwait(false);
        await Task.WhenAll(_workers.Keys).ConfigureAwait(false);
        _commands.Dispose();
        _saving.Dispose();
        _stop.Dispose();
    }
}
