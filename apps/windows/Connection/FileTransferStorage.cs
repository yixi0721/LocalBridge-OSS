using System.Globalization;
using System.IO;
using System.Security.Cryptography;

namespace LocalBridge.Windows.Connection;

internal sealed record ReceiveTarget(string Path, bool Create);
internal sealed record FilePlace(string Item, string Directory);
internal sealed record StagedFiles(TransferEntry[] Entries, FilePlace[] Places);

internal static class FileTransferStorage
{
    public static string Part(string directory, int index) => Path.Combine(directory, index.ToString(CultureInfo.InvariantCulture) + ".part");

    public static StagedFiles Stage(string directory, string[] paths, CancellationToken stop)
    {
        var manifest = new List<TransferEntry>();
        var places = new List<FilePlace>();
        foreach (var path in paths) StagePath(Path.GetFullPath(path), -1, 0);
        return new(manifest.ToArray(), places.ToArray());

        void StagePath(string path, int parent, int depth)
        {
            stop.ThrowIfCancellationRequested();
            if (manifest.Count >= FileManifest.MaxItems || depth >= FileManifest.MaxDepth)
                throw new InvalidDataException("Selected file tree is too large.");
            var attributes = File.GetAttributes(path);
            if (attributes.HasFlag(FileAttributes.ReparsePoint) && (parent != -1 || attributes.HasFlag(FileAttributes.Directory)))
                throw new IOException("Linked items are unavailable for folder transfer.");
            var name = FileManifest.PortableName(new DirectoryInfo(path).Name);
            var index = manifest.Count;
            var isDirectory = attributes.HasFlag(FileAttributes.Directory);
            places.Add(new(path, isDirectory ? path : Path.GetDirectoryName(path)!));
            if (isDirectory)
            {
                manifest.Add(new(parent, name, -1, null));
                foreach (var item in Directory.EnumerateFileSystemEntries(path)) StagePath(item, index, depth + 1);
                return;
            }

            using var source = File.OpenRead(path);
            using var target = new FileStream(Part(directory, index), FileMode.CreateNew, FileAccess.Write);
            var hash = CopyAndHash(source, target, stop);
            target.Flush(flushToDisk: true);
            manifest.Add(new(parent, name, target.Length, hash));
        }
    }

    public static StagedFiles Restage(string directory, FileTransferRecord record, CancellationToken stop)
    {
        var places = record.Places!;
        for (var index = 0; index < record.Entries.Length; index++)
        {
            stop.ThrowIfCancellationRequested();
            var entry = record.Entries[index];
            if (entry.IsDirectory) continue;
            using var source = File.OpenRead(places[index].Item);
            using var target = new FileStream(Part(directory, index), FileMode.CreateNew, FileAccess.Write);
            if (source.Length != entry.Size || CopyAndHash(source, target, stop) != entry.Hash || target.Length != entry.Size)
                throw new InvalidDataException("Original transfer file has changed.");
            target.Flush(flushToDisk: true);
        }
        return new(record.Entries, places);
    }

    public static void Verify(string directory, TransferEntry[] entries, CancellationToken stop)
    {
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            stop.ThrowIfCancellationRequested();
            if (entry.IsDirectory) continue;
            var path = Part(directory, index);
            if (!File.Exists(path)) throw new InvalidDataException("Staged file is unavailable.");
            using var file = File.OpenRead(path);
            if (entry.Size != file.Length || entry.Hash != CopyAndHash(file, null, stop))
                throw new InvalidDataException("File integrity check failed.");
        }
    }

    public static string CopyAndHash(Stream input, Stream? output, CancellationToken stop)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[FileFrame.ChunkSize];
        while (true)
        {
            stop.ThrowIfCancellationRequested();
            var count = input.Read(buffer);
            if (count == 0) break;
            hash.AppendData(buffer.AsSpan(0, count));
            output?.Write(buffer.AsSpan(0, count));
        }
        return LanWire.Hex(hash.GetHashAndReset());
    }
}

internal sealed class WindowsReceiveStorage(Func<bool, ReceiveTarget> target)
{
    public string?[] Prepare(TransferEntry[] entries, string? temporary)
    {
        var roots = new string?[2];
        foreach (var photos in entries.Where(item => item.Parent < 0).Select(item => item.IsPhoto).Distinct())
        {
            var choice = temporary is null ? target(photos) : new ReceiveTarget(temporary, false);
            var path = Path.GetFullPath(choice.Path);
            if (choice.Create) Directory.CreateDirectory(path);
            if (!Directory.Exists(path)) throw new DirectoryNotFoundException();
            using var probe = new FileStream(Path.Combine(path, $".localbridge-{Guid.NewGuid():N}.tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            roots[photos ? 1 : 0] = path;
        }
        return roots;
    }

    public FilePlace[] Save(string staging, TransferEntry[] entries, string?[] roots, CancellationToken stop)
    {
        var places = new FilePlace[entries.Length];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < entries.Length; index++)
        {
            stop.ThrowIfCancellationRequested();
            var entry = entries[index];
            var folder = entry.Parent < 0 ? roots[entry.IsPhoto ? 1 : 0]! : places[entry.Parent].Item;
            var path = entry.IsDirectory ? SaveFolder(folder, entry.Name, used)
                : SaveFile(folder, entry, FileTransferStorage.Part(staging, index), stop);
            places[index] = new(path, entry.IsDirectory ? path : folder);
            used.Add(path);
        }
        return places;
    }

    private static string SaveFolder(string folder, string name, HashSet<string> used)
    {
        for (var suffix = 0; suffix < 10_000; suffix++)
        {
            var candidate = Path.Combine(folder, suffix == 0 ? name : FileManifest.NumberedName(name, suffix, directory: true));
            if (used.Contains(candidate)) continue;
            var attributes = Attributes(candidate);
            if (attributes is null)
            {
                Directory.CreateDirectory(candidate);
                attributes = Attributes(candidate);
            }
            if (attributes is { } value && (value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                return candidate;
        }
        throw new IOException("No available folder name.");
    }

    private static string SaveFile(string folder, TransferEntry entry, string source, CancellationToken stop)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException();
        var temporary = Path.Combine(folder, $".localbridge-{Guid.NewGuid():N}.tmp");
        var created = false;
        var staged = false;
        try
        {
            for (var suffix = 0; suffix < 10_000; suffix++)
            {
                stop.ThrowIfCancellationRequested();
                var candidate = Path.Combine(folder, suffix == 0 ? entry.Name : FileManifest.NumberedName(entry.Name, suffix, directory: false));
                var attributes = Attributes(candidate);
                if (attributes is { } value)
                {
                    if ((value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0 && new FileInfo(candidate).Length == entry.Size)
                    {
                        using var existing = File.OpenRead(candidate);
                        if (FileTransferStorage.CopyAndHash(existing, null, stop) == entry.Hash) return candidate;
                    }
                    continue;
                }

                if (!staged)
                {
                    using var input = File.OpenRead(source);
                    using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    created = true;
                    var hash = FileTransferStorage.CopyAndHash(input, output, stop);
                    output.Flush(flushToDisk: true);
                    if (output.Length != entry.Size || hash != entry.Hash) throw new InvalidDataException("File integrity check failed.");
                    staged = true;
                }
                stop.ThrowIfCancellationRequested();
                try { File.Move(temporary, candidate); return candidate; }
                catch (IOException) when (Attributes(candidate) is not null) { suffix--; }
            }
            throw new IOException("No available file name.");
        }
        finally
        {
            try { if (created) File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
