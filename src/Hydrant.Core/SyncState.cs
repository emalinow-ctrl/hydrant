using System.Buffers.Binary;
using System.Text;

namespace Hydrant.Core;

/// <summary>
/// The last state both sides agreed on for one file: the remote version Hydrant wrote or saw, and the local
/// file's size, last-write time and SHA-256 at that moment. Every precondition is built from this.
/// </summary>
public sealed record SyncedFile(RemoteVersion Remote, long LocalSize, long LocalWriteTicks, string ContentSha256);

/// <summary>
/// Path to <see cref="SyncedFile"/> map, saved as one checksummed file written by replace, so a crash leaves the
/// old copy or the new one and never a mix. The journal can rebuild everything after the last save, because every
/// commit is journaled before it is saved here.
/// </summary>
public sealed class SyncStateStore
{
    public const string FileName = "sync-state.bin";

    private static ReadOnlySpan<byte> Magic => "HSS1"u8;
    private const int MaxEntries = 50_000_000;

    private readonly string _path;
    private readonly Dictionary<string, SyncedFile> _files;
    private readonly object _gate = new();

    private SyncStateStore(string path, Dictionary<string, SyncedFile> files)
    {
        _path = path;
        _files = files;
    }

    public static SyncStateStore Open(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string path = Path.Combine(directory, FileName);
        var files = new Dictionary<string, SyncedFile>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(path))
        {
            Load(File.ReadAllBytes(path), files);
        }
        return new SyncStateStore(path, files);
    }

    public int Count
    {
        get { lock (_gate) { return _files.Count; } }
    }

    public bool TryGet(string path, out SyncedFile file)
    {
        lock (_gate)
        {
            return _files.TryGetValue(IVfsHost.NormalizeRelativePath(path), out file!);
        }
    }

    public void Set(string path, SyncedFile file)
    {
        lock (_gate)
        {
            _files[IVfsHost.NormalizeRelativePath(path)] = file;
        }
    }

    public bool Remove(string path)
    {
        lock (_gate)
        {
            return _files.Remove(IVfsHost.NormalizeRelativePath(path));
        }
    }

    public IReadOnlyList<KeyValuePair<string, SyncedFile>> Snapshot()
    {
        lock (_gate)
        {
            return [.. _files];
        }
    }

    /// <summary>Writes the map to disk and flushes it before it replaces the previous copy.</summary>
    public void Save()
    {
        byte[] bytes;
        lock (_gate)
        {
            bytes = Serialize(_files);
        }
        string tmp = _path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(bytes);
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, _path, overwrite: true);
    }

    internal static byte[] Serialize(Dictionary<string, SyncedFile> files)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Magic);
            w.Write(files.Count);
            foreach ((string path, SyncedFile f) in files.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            {
                w.Write(path);
                w.Write(f.Remote.Value ?? string.Empty);
                w.Write(f.Remote.Size);
                w.Write(f.LocalSize);
                w.Write(f.LocalWriteTicks);
                w.Write(f.ContentSha256);
            }
        }
        byte[] body = ms.ToArray();
        byte[] all = new byte[body.Length + 4];
        body.CopyTo(all, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(all.AsSpan(body.Length), Crc32C.Compute(body));
        return all;
    }

    internal static void Load(byte[] bytes, Dictionary<string, SyncedFile> into)
    {
        if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("Not a Hydrant sync state file.");
        }
        ReadOnlySpan<byte> body = bytes.AsSpan(0, bytes.Length - 4);
        if (Crc32C.Compute(body) != BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 4)))
        {
            throw new InvalidDataException("The sync state file is damaged (checksum mismatch).");
        }
        using var r = new BinaryReader(new MemoryStream(bytes, 4, bytes.Length - 8), Encoding.UTF8);
        int count = r.ReadInt32();
        if (count < 0 || count > MaxEntries)
        {
            throw new InvalidDataException("The sync state file has an impossible entry count.");
        }
        try
        {
            for (int i = 0; i < count; i++)
            {
                string path = r.ReadString();
                string remoteValue = r.ReadString();
                long remoteSize = r.ReadInt64();
                var remote = string.IsNullOrEmpty(remoteValue)
                    ? RemoteVersion.None
                    : new RemoteVersion(remoteValue, remoteSize);
                into[path] = new SyncedFile(remote, r.ReadInt64(), r.ReadInt64(), r.ReadString());
            }
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("The sync state file is truncated.", ex);
        }
    }
}
