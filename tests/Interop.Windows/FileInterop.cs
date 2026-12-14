using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using LocalBridge.Windows.Connection;

internal static class FileInterop
{
    private const string PhoneA = "File Interop Android A";
    private const string PhoneB = "File Interop Android B";
    private const string AndroidCover = "封面.png";
    private static readonly byte[] Pixel = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+j9ZkAAAAASUVORK5CYII=");

    public static async Task VerifyReconnectAsync()
    {
        var root = Directory.CreateTempSubdirectory("LocalBridge-FileLink-");
        var received = Path.Combine(root.FullName, "received");
        Directory.CreateDirectory(received);
        try
        {
            await using var transfers = new FileTransfers(Path.Combine(root.FullName, "transfers"), _ => new ReceiveTarget(received, false));
            var sent = new ConcurrentQueue<FileFrame>();
            var abort = Task.FromResult<string?>(null);
            var peer = new string('a', 64);
            var association = new string('b', 64);
            var permission = DevicePermissions.Initial with { AutoReceive = true };
            var calls = 0;
            var stale = new FileLink(peer, association, "File Interop", () => ++calls <= 3 ? permission : null, sent.Enqueue, () => { });
            byte[] content = [1, 4, 9];
            var id = Guid.NewGuid();
            var offer = new FileFrame(FileCommand.Offer, id, FileManifest.Encode(
                [new(-1, "reconnect.bin", content.Length, Convert.ToHexStringLower(SHA256.HashData(content)))]));

            transfers.Attach(stale);
            transfers.OnFrame(stale, offer);
            var waiting = await Until(() => transfers.Snapshot.FirstOrDefault(item => item.Id == id), abort, 4_000);
            Check(waiting.Phase == TransferPhase.Reconnecting, $"Stale session moved the incoming file to {waiting.Phase}");
            Check(!sent.Any(frame => frame.Command == FileCommand.Rejected), "Stale session sent a rejection");

            var replacement = stale with { Permissions = () => permission };
            transfers.Attach(replacement);
            transfers.OnFrame(replacement, offer);
            var request = await Until(() => sent.FirstOrDefault(frame => frame.Id == id && frame.Command == FileCommand.Request), abort, 4_000);
            var cursor = request.Cursor;
            var data = FileFrame.WithCursor(FileCommand.Data, id, cursor.Index, cursor.Offset, content.Length);
            content.CopyTo(data.Body, FileFrame.CursorSize);
            transfers.OnFrame(replacement, data);
            await Until(() => transfers.Snapshot.FirstOrDefault(item => item.Id == id && item.Phase == TransferPhase.Completed), abort, 4_000);
            Check(File.ReadAllBytes(Path.Combine(received, "reconnect.bin")).SequenceEqual(content), "Resumed file contents changed");

            var denied = replacement with { Permissions = () => permission with { Files = false } };
            var deniedId = Guid.NewGuid();
            transfers.Attach(denied);
            transfers.OnFrame(denied, new(FileCommand.Offer, deniedId, offer.Body));
            await Until(() => sent.FirstOrDefault(frame => frame.Id == deniedId && frame.Command == FileCommand.Rejected), abort, 4_000);
            Check(transfers.Snapshot.All(item => item.Id != deniedId), "Explicitly denied offer was accepted");
            Console.WriteLine("WINDOWS FILE_LINK_RECONNECT_AND_EXPLICIT_DENIAL PASS");
        }
        finally
        {
            var temporaryRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
            if (string.Equals(root.Parent?.FullName, temporaryRoot, StringComparison.OrdinalIgnoreCase) &&
                (root.Attributes & FileAttributes.ReparsePoint) == 0) root.Delete(recursive: true);
        }
    }

    public static async Task RunAsync(IPAddress listen, bool verifyHistory, bool verifySystem)
    {
        var run = Guid.NewGuid().ToString("N");
        var root = Path.Combine(Path.GetTempPath(), "LocalBridge-FileInterop-" + run);
        var key = "LocalBridge FileInterop " + run;
        var trust = Path.Combine(root, "trust");
        var photos = Path.Combine(root, "photos");
        var files = Path.Combine(root, "files");
        var once = Path.Combine(root, "temporary");
        var source = Path.Combine(root, "source");
        var selectedFiles = files;
        foreach (var folder in new[] { photos, files, once, source }) Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(photos, AndroidCover), "original Windows image");
        File.WriteAllText(Path.Combine(files, "same.txt"), "identical fixture");
        var abort = Task.Run(Console.ReadLine);
        var stage = "pair both Android profiles";
        try
        {
            await using var bridge = new LanBridge(trust, key, "File Interop Windows", listen, discoveryPort: 0,
                photosOnly => new ReceiveTarget(photosOnly ? photos : Volatile.Read(ref selectedFiles), false));
            bridge.SetPairingOpen(true);
            Console.WriteLine($"READY {bridge.Port} {bridge.DiscoveryPort} {bridge.Id}");
            Console.Out.Flush();
            var decisions = new HashSet<Guid>();
            var peers = await Until(() =>
            {
                var snapshot = bridge.Snapshot;
                if (snapshot.Prompt is { } prompt && decisions.Add(prompt.RequestId))
                {
                    Check(prompt.Name is PhoneA or PhoneB, "Unexpected pairing peer");
                    bridge.RespondToPairing(prompt.RequestId, true);
                }
                return snapshot.Devices.Count(device => device.Online) == 2 ? snapshot.Devices : null;
            }, abort, 40_000);
            var a = peers.Single(device => device.Name == PhoneA);
            var b = peers.Single(device => device.Name == PhoneB);
            Check(bridge.SetPermissions(a.Id, a.Permissions with { AutoReceive = true }), "Windows auto-receive profile A");
            Check(!bridge.Snapshot.Devices.Single(device => device.Id == b.Id).Permissions.AutoReceive, "Windows profile B stays manual");
            if (verifyHistory) Check(bridge.SetPermissions(b.Id, b.Permissions with { Text = false }), "Windows text denied to profile B");

            stage = "exchange a mixed directory batch";
            var resumeFile = Path.Combine(source, "resume.bin");
            using (var output = File.Create(resumeFile))
            {
                var block = Enumerable.Range(0, FileFrame.ChunkSize).Select(i => (byte)(i % 251)).ToArray();
                for (var count = 0; count < 192; count++) output.Write(block);
            }
            var image = Path.Combine(source, "desktop.png");
            File.WriteAllBytes(image, Pixel);
            var desktopFolder = Path.Combine(source, "Desktop folder");
            Directory.CreateDirectory(Path.Combine(desktopFolder, "empty"));
            File.WriteAllText(Path.Combine(desktopFolder, "inside.txt"), "nested Windows fixture");
            var large = bridge.SendFiles(a.Id, [resumeFile, image, desktopFolder]) ?? throw new InvalidOperationException("Queue Windows batch");

            await Until(() =>
            {
                var batch = bridge.Files.Snapshot.FirstOrDefault(view => view.Incoming && view.Name == AndroidCover);
                Check(batch?.Phase != TransferPhase.AwaitingApproval, "Windows profile A required confirmation");
                return batch?.Phase == TransferPhase.Completed ? batch : null;
            }, abort);
            Check(File.ReadAllText(Path.Combine(photos, AndroidCover)) == "original Windows image", "Original photo kept");
            Check(File.ReadAllBytes(Path.Combine(photos, "封面 (1).png")).SequenceEqual(Pixel), "Renamed photo is unchanged");
            Check(File.ReadAllText(Path.Combine(files, "same.txt")) == "identical fixture" && !File.Exists(Path.Combine(files, "same (1).txt")), "Identical file skipped");
            Check(File.ReadAllBytes(Path.Combine(files, "项目", "内部", "内嵌.png")).SequenceEqual(Pixel), "Nested photo stays in ordinary folder");
            Check(Directory.Exists(Path.Combine(files, "项目", "空文件夹")) && new FileInfo(Path.Combine(files, "项目", "空白.txt")).Length == 0,
                "Empty directory and file preserved");
            Console.WriteLine("WINDOWS AUTO_RECEIVE_MIXED_DEDUP PASS");

            stage = "resume Windows to Android";
            await Until(() => Outgoing(bridge, large, TransferPhase.Completed), abort, 55_000);
            await Until(() =>
            {
                var incoming = bridge.Files.Snapshot.FirstOrDefault(view => view.Incoming && view.Name == "phone-resume.bin");
                stage = $"resume Android to Windows ({incoming?.Phase}, {incoming?.Bytes}/{incoming?.Total})";
                return incoming?.Phase == TransferPhase.Completed ? incoming : null;
            }, abort, 55_000);
            using (var resumed = File.OpenRead(Path.Combine(files, "phone-resume.bin")))
            using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var block = Enumerable.Range(0, FileFrame.ChunkSize).Select(i => (byte)(250 - i % 251)).ToArray();
                for (var count = 0; count < 192; count++) digest.AppendData(block);
                Check(resumed.Length == 48L * 1024 * 1024 && SHA256.HashData(resumed).SequenceEqual(digest.GetHashAndReset()), "Android-to-Windows resumed file hash");
            }
            Console.WriteLine("WINDOWS REVERSE_RESUME_SHA256 PASS");
            stage = "select a one-time directory on Windows";
            var manual = await Until(() => Incoming(bridge, "manual.txt", TransferPhase.AwaitingApproval), abort);
            Check(!File.Exists(Path.Combine(files, "manual.txt")), "Manual batch not saved before decision");
            Volatile.Write(ref selectedFiles, Path.Combine(root, "missing"));
            Check(bridge.Files.Approve(manual.Id, true), "Approve one batch");
            await Until(() => Incoming(bridge, "manual.txt", TransferPhase.DirectoryUnavailable), abort);
            Check(bridge.Files.Resume(manual.Id, once), "Select temporary target");
            var saved = await Until(() => Incoming(bridge, "manual.txt", TransferPhase.Completed), abort);
            Check(saved.Location == once && File.ReadAllText(Path.Combine(once, "manual.txt")) == "manual fixture", "Actual isolated save path");
            Check(!File.Exists(Path.Combine(files, "manual.txt")) && !Directory.Exists(selectedFiles), "Unavailable configured folder was not silently replaced");
            Volatile.Write(ref selectedFiles, files);
            Console.WriteLine("WINDOWS APPROVAL_TEMPORARY_DIRECTORY_RESUME PASS");

            stage = "refused permission and hash mismatch";
            var deniedPath = Path.Combine(source, "denied.txt");
            File.WriteAllText(deniedPath, "should be rejected");
            var denied = bridge.SendFiles(b.Id, [deniedPath]) ?? throw new InvalidOperationException("Queue denied fixture");
            await Until(() => Outgoing(bridge, denied, TransferPhase.Rejected), abort);
            var corruptPath = Path.Combine(source, "integrity.txt");
            File.WriteAllText(corruptPath, "original staged bytes");
            var corrupt = bridge.SendFiles(a.Id, [corruptPath]) ?? throw new InvalidOperationException("Queue integrity fixture");
            await Until(() => Outgoing(bridge, corrupt, TransferPhase.WaitingForReceiver), abort);
            using (var part = File.Open(Path.Combine(trust, "transfers", $"out-{corrupt:N}", "0.part"), FileMode.Open, FileAccess.Write))
                part.WriteByte((byte)'X');
            await Until(() => Outgoing(bridge, corrupt, TransferPhase.Failed), abort);
            Console.WriteLine("WINDOWS REMOTE_PERMISSION_AND_INTEGRITY PASS");

            stage = "cancel and Android auto-accept";
            await Until(() => Incoming(bridge, "enable.txt", TransferPhase.Completed), abort);
            var automaticPath = Path.Combine(source, "auto-win.txt");
            File.WriteAllText(automaticPath, "automatically received");
            var automatic = bridge.SendFiles(a.Id, [automaticPath]) ?? throw new InvalidOperationException("Queue automatic fixture");
            await Until(() => Outgoing(bridge, automatic, TransferPhase.Completed), abort);
            await Until(() => Incoming(bridge, "cancel.txt", TransferPhase.Canceled), abort);
            Check(!File.Exists(Path.Combine(files, "cancel.txt")), "Canceled batch was not saved");
            Console.WriteLine("WINDOWS CANCEL_AND_REMOTE_AUTO_RECEIVE PASS");
            if (verifySystem)
                await VerifySystemAsync(bridge, a.Id, abort, resumeFile, files, value => stage = value);
            if (verifyHistory)
            {
                stage = "bidirectional text, links and history";
                await VerifyHistoryAsync(bridge, a, b, abort, root, trust, photos, files, once, manual.Id, automaticPath, value => stage = value);
            }
            Console.WriteLine("WINDOWS PASS");
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"WINDOWS FAIL {stage} ({error.GetType().Name}): {error.Message}");
            Environment.ExitCode = 1;
        }
        finally
        {
            if (CngKey.Exists(key)) { using var cng = CngKey.Open(key); cng.Delete(); }
            var resolved = new DirectoryInfo(root);
            if (resolved.Exists && resolved.Name == "LocalBridge-FileInterop-" + run &&
                string.Equals(resolved.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())), StringComparison.OrdinalIgnoreCase) &&
                (resolved.Attributes & FileAttributes.ReparsePoint) == 0) resolved.Delete(recursive: true);
        }
    }

    private static async Task VerifySystemAsync(LanBridge bridge, string peer, Task<string?> abort,
        string fixture, string files, Action<string> setStage)
    {
        setStage("uninterrupted bidirectional throughput");
        const int sizeMiB = 48;
        var source = Path.GetDirectoryName(fixture)!;
        var profile = Path.Combine(source, "throughput-windows.bin");
        File.Copy(fixture, profile);
        var timer = Stopwatch.StartNew();
        var id = bridge.SendFiles(peer, [profile]) ?? throw new InvalidOperationException("Queue throughput fixture");
        await Until(() => Outgoing(bridge, id, TransferPhase.Completed), abort, 55_000);
        Console.WriteLine(FormattableString.Invariant($"WINDOWS THROUGHPUT {sizeMiB} MiB {timer.Elapsed.TotalSeconds:F2} s {sizeMiB / timer.Elapsed.TotalSeconds:F2} MiB/s"));
        await Until(() => Incoming(bridge, "throughput-android.bin", TransferPhase.Completed), abort, 55_000);
        using (var received = File.OpenRead(Path.Combine(files, "throughput-android.bin")))
        using (var expected = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        {
            var block = Enumerable.Range(0, FileFrame.ChunkSize).Select(i => (byte)(250 - i % 251)).ToArray();
            for (var count = 0; count < 192; count++) expected.AppendData(block);
            Check(received.Length == sizeMiB * 1024L * 1024 && SHA256.HashData(received).SequenceEqual(expected.GetHashAndReset()),
                "Android uninterrupted fixture integrity");
        }

        setStage("automatic file resume after disconnect");
        var interrupted = Path.Combine(source, "reconnect-live.bin");
        File.Copy(fixture, interrupted);
        var reconnect = bridge.SendFiles(peer, [interrupted]) ?? throw new InvalidOperationException("Queue reconnect fixture");
        await Until(() => Outgoing(bridge, reconnect, TransferPhase.Reconnecting), abort, 45_000);
        await Until(() => Outgoing(bridge, reconnect, TransferPhase.Completed), abort, 55_000);
        Console.WriteLine("WINDOWS AUTOMATIC_RESUME PASS");

        setStage("Android receive directory retry");
        await Until(() => Incoming(bridge, "directory-ready.txt", TransferPhase.Completed), abort);
        var directory = Path.Combine(source, "directory-retry.txt");
        File.WriteAllText(directory, "directory fault fixture");
        var blocked = bridge.SendFiles(peer, [directory]) ?? throw new InvalidOperationException("Queue directory fixture");
        await Until(() => Outgoing(bridge, blocked, TransferPhase.RemoteDirectoryUnavailable), abort);
        Check(bridge.SendText(peer, "Directory fault observed") is not null, "Signal remote directory fault");
        await Until(() => Outgoing(bridge, blocked, TransferPhase.Completed), abort);
        Console.WriteLine("WINDOWS ANDROID_DIRECTORY_RETRY PASS");
    }

    private static async Task VerifyHistoryAsync(LanBridge bridge, ConnectedDevice a, ConnectedDevice b, Task<string?> abort,
        string root, string trust, string photos, string files, string once, Guid manualId, string automaticPath, Action<string> stage)
    {
        await Until(() => bridge.Snapshot.Devices.Count(device => device.TextReady) == 2 ? bridge.Snapshot : null, abort);
        var windowsText = "电脑第一行\n\n" + new string('桥', 2_500);
        var androidText = "手机第一行\n\n" + new string('桥', 2_500);
        const string windowsLink = "https://example.test/windows?source=interop#history";
        const string androidLink = "https://example.test/android?source=interop#history";
        Check(bridge.SendText(a.Id, " \n ") is null && bridge.SendText(a.Id, new string('x', TransferText.MaxBytes + 1)) is null &&
            TransferText.WebLink("file:///fixture.txt") is null, "Text limits and explicit web link scheme");
        var sentText = bridge.SendText(a.Id, windowsText) ?? throw new InvalidOperationException("Queue Windows text");
        var sentLink = bridge.SendText(a.Id, windowsLink) ?? throw new InvalidOperationException("Queue Windows link");
        var denied = bridge.SendText(b.Id, "Windows synthetic denied text") ?? throw new InvalidOperationException("Queue denied text");
        await Until(() => Text(bridge, sentText, TransferPhase.Completed), abort);
        await Until(() => Text(bridge, sentLink, TransferPhase.Completed), abort);
        await Until(() => Text(bridge, denied, TransferPhase.Rejected), abort);
        await Until(() => bridge.Texts.Snapshot.FirstOrDefault(item => item.Incoming && item.Peer == a.Id && item.Text == androidText), abort);
        var link = await Until(() => bridge.Texts.Snapshot.FirstOrDefault(item => item.Incoming && item.Text == androidLink), abort);
        Check(TransferText.WebLink(link.Text)?.AbsoluteUri == androidLink && bridge.Texts.Snapshot.All(item => !item.Incoming || item.Peer != b.Id),
            "Android HTTPS link and receiver's per-device permissions");
        Console.WriteLine("WINDOWS TEXT_LINK_PERMISSIONS PASS");

        stage("Windows historical actual paths and original batch resend");
        var manual = bridge.Files.History.Single(item => item.Id == manualId && item.Incoming);
        var mixed = bridge.Files.History.Single(item => item.Incoming && item.Entries.FirstOrDefault()?.Name == AndroidCover);
        var manualPath = Path.Combine(once, "manual.txt");
        Check(manual.Places?.Single() == new FilePlace(manualPath, once) && manual.PeerName == PhoneB &&
            mixed.Places?[0].Item == Path.Combine(photos, "封面 (1).png") &&
            mixed.Places?[1].Item == Path.Combine(files, "same.txt"), "Actual paths after target change, rename and deduplication");
        using (var oldDocument = File.OpenRead(manualPath)) Check(oldDocument.Length > 0, "Historical received file is readable");

        File.WriteAllText(Path.Combine(files, "项目", "unrelated-fixture.txt"), "outside transferred manifest");
        var resend = bridge.ResendFiles(mixed) ?? throw new InvalidOperationException("Resend inbound Windows batch");
        await Until(() =>
        {
            var outbound = bridge.Files.Snapshot.FirstOrDefault(item => !item.Incoming && item.Id == resend);
            stage($"Windows historical batch resend ({outbound?.Phase})");
            Check(outbound?.Phase is not (TransferPhase.Failed or TransferPhase.Rejected or TransferPhase.Canceled),
                "Windows historical batch resend ended without saving");
            return outbound?.Phase == TransferPhase.Completed ? outbound : null;
        }, abort);
        stage("Android history resend received on Windows");
        var receivedAgain = await Until(() => Incoming(bridge, "auto-win.txt", TransferPhase.Completed), abort);
        Check(File.ReadAllText(Path.Combine(files, "auto-win.txt")) == "automatically received", "Android resent received file");

        stage("Windows modified source, history deletion and reload");
        var original = bridge.Files.History.Single(item => !item.Incoming && item.Entries.FirstOrDefault()?.Name == "auto-win.txt");
        File.WriteAllText(automaticPath, "changed source fixture");
        var changed = bridge.ResendFiles(original) ?? throw new InvalidOperationException("Queue changed file fixture");
        await Until(() => Outgoing(bridge, changed, TransferPhase.Failed), abort);
        Check(await bridge.Files.DeleteRecordAsync(manual.Id, true) && bridge.Files.History.All(item => item.Id != manual.Id) && File.Exists(manualPath),
            "Delete one history row without removing its file");
        Check(await bridge.Texts.DeleteRecordAsync(link) && bridge.Texts.Snapshot.All(item => item.Id != link.Id), "Delete a received link");
        Check(await bridge.ClearHistoryAsync() && bridge.Files.History.Count == 0 && bridge.Texts.Snapshot.Count == 0 &&
            File.Exists(Path.Combine(files, "auto-win.txt")) && File.Exists(manualPath), "Clear file and text history without file deletion");

        await using var reopenedFiles = new FileTransfers(Path.Combine(trust, "transfers"), _ => new ReceiveTarget(files, false));
        await using var reopenedTexts = new TextTransfers(Path.Combine(trust, "texts"));
        Check(reopenedFiles.History.Count == 0 && reopenedTexts.Snapshot.Count == 0 && reopenedFiles.Snapshot.All(item => item.Id != receivedAgain.Id),
            "Deleted records stay hidden after loading durable receipts");

        var legacyRoot = Path.Combine(root, "legacy");
        var legacy = Guid.NewGuid();
        var journal = Path.Combine(legacyRoot, $"in-{legacy:N}");
        Directory.CreateDirectory(journal);
        File.WriteAllText(Path.Combine(journal, "state.json"), JsonSerializer.Serialize(new
        {
            Id = legacy, Peer = b.Id, Association = new string('a', 64), Incoming = true, Created = DateTimeOffset.UtcNow.AddDays(-8),
            Entries = manual.Entries, Approved = true, Result = TransferPhase.Completed, Location = once
        }));
        await using var restored = new FileTransfers(legacyRoot, _ => new ReceiveTarget(files, false));
        Check(restored.History.Single() is { CanResend: false, Location: var location } && location == once, "Read module 05 journal without inventing a file path");
        Console.WriteLine("WINDOWS HISTORY_ACTUAL_PATHS_RESEND_CLEAR_REOPEN_LEGACY PASS");
    }

    private static TextTransferRecord? Text(LanBridge bridge, Guid id, TransferPhase phase) => bridge.Texts.Snapshot
        .FirstOrDefault(item => !item.Incoming && item.Id == id && item.Phase == phase);

    private static FileTransferView? Incoming(LanBridge bridge, string name, TransferPhase phase) => bridge.Files.Snapshot
        .FirstOrDefault(item => item.Incoming && item.Name == name && item.Phase == phase);

    private static FileTransferView? Outgoing(LanBridge bridge, Guid id, TransferPhase phase) => bridge.Files.Snapshot
        .FirstOrDefault(item => !item.Incoming && item.Id == id && item.Phase == phase);

    private static async Task<T> Until<T>(Func<T?> check, Task<string?> abort, int milliseconds = 22_000) where T : class
    {
        var until = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < until)
        {
            if (abort.IsCompletedSuccessfully && abort.Result == "STOP") throw new OperationCanceledException("Android ended the fixture");
            if (check() is { } result) return result;
            await Task.Delay(20);
        }
        throw new TimeoutException("Expected fixture state was not observed");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
