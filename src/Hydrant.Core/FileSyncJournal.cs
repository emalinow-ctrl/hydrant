using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Text;

namespace Hydrant.Core;

/// <summary>
/// Append-only, crash-safe <see cref="ISyncJournal"/> in one file per mount.
/// </summary>
/// <remarks>
/// <para>File layout: an 8-byte header (<c>"HSJ1"</c> and a format version), then records of
/// <c>[u32 payload length][u32 CRC-32C of payload][payload]</c>. A payload holds the LSN, kind, timestamp,
/// remote version size and four length-prefixed UTF-8 strings (path, other path, version value, detail).</para>
/// <para>Durability: <see cref="AppendAsync"/> returns only after its record is flushed to disk. Appends that arrive
/// while a flush is running are written and flushed together (group commit), so many events cost one flush.</para>
/// <para>Recovery: on open, records are read until the first one that is cut short or fails its CRC. That tail is a
/// write the process did not finish before it died; it is cut off and the journal carries on from the last good LSN.
/// The checkpoint LSN lives in a sibling file replaced atomically.</para>
/// </remarks>
public sealed class FileSyncJournal : ISyncJournal
{
    public const string LogFileName = "sync-journal.log";
    public const string CheckpointFileName = "sync-journal.checkpoint";

    private static ReadOnlySpan<byte> Magic => "HSJ1"u8;
    private const int FormatVersion = 1;
    private const int HeaderBytes = 8;
    private const int RecordHeaderBytes = 8;
    private const int MaxPayloadBytes = 1 << 20;

    private readonly string _checkpointPath;
    private readonly FileStream _log;
    private readonly object _gate = new();
    private readonly List<Pending> _queue = [];
    private bool _flushing;
    private long _nextLsn;
    private long _checkpointLsn;
    private long _durableEnd;
    private bool _disposed;

    private FileSyncJournal(string directory, FileStream log, long nextLsn, long checkpointLsn)
    {
        _checkpointPath = Path.Combine(directory, CheckpointFileName);
        _log = log;
        _nextLsn = nextLsn;
        _checkpointLsn = checkpointLsn;
        _durableEnd = log.Length;
    }

    /// <summary>LSN the next append will get.</summary>
    public long NextLsn
    {
        get { lock (_gate) { return _nextLsn; } }
    }

    /// <summary>Highest LSN marked settled by <see cref="CheckpointAsync"/>, or 0.</summary>
    public long CheckpointLsn
    {
        get { lock (_gate) { return _checkpointLsn; } }
    }

    /// <summary>Bytes cut off a torn tail when this journal was opened. 0 after a clean shutdown.</summary>
    public long RecoveredTornBytes { get; private init; }

    public static FileSyncJournal Open(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        if (!Directory.Exists(directory))
        {
            CreatePrivateDirectory(directory);
        }
        string logPath = Path.Combine(directory, LogFileName);

        var log = new FileStream(logPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, 4096, FileOptions.None);
        try
        {
            if (log.Length == 0)
            {
                Span<byte> header = stackalloc byte[HeaderBytes];
                Magic.CopyTo(header);
                BinaryPrimitives.WriteInt32LittleEndian(header[4..], FormatVersion);
                log.Write(header);
                log.Flush(flushToDisk: true);
            }
            else
            {
                ValidateHeader(log, logPath);
            }

            (long goodEnd, long lastLsn) = Scan(log, onRecord: null);
            long torn = log.Length - goodEnd;
            if (torn > 0)
            {
                log.SetLength(goodEnd);
                log.Flush(flushToDisk: true);
            }
            log.Position = goodEnd;

            long checkpoint = ReadCheckpoint(Path.Combine(directory, CheckpointFileName));
            return new FileSyncJournal(directory, log, lastLsn + 1, checkpoint) { RecoveredTornBytes = torn };
        }
        catch
        {
            log.Dispose();
            throw;
        }
    }

    public ValueTask<long> AppendAsync(JournalRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();

        var pending = new Pending(record);
        bool lead;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            pending.Lsn = _nextLsn++;
            _queue.Add(pending);
            lead = !_flushing;
            if (lead)
            {
                _flushing = true;
            }
        }

        if (lead)
        {
            FlushQueue();
        }

        // The record is durable once its batch's flush completes; cancellation after enqueueing would
        // leave the caller unsure whether it was written, so it is not observed past this point.
        return new ValueTask<long>(pending.Done.Task);
    }

    /// <summary>Writes and flushes every queued record, then any that arrived meanwhile, until the queue is empty.</summary>
    private void FlushQueue()
    {
        while (true)
        {
            Pending[] batch;
            lock (_gate)
            {
                if (_queue.Count == 0)
                {
                    _flushing = false;
                    return;
                }
                batch = [.. _queue];
                _queue.Clear();
            }

            try
            {
                var writer = new ArrayBufferWriter<byte>(batch.Length * 128);
                foreach (Pending p in batch)
                {
                    WriteRecord(writer, p.Record with { Lsn = p.Lsn });
                }
                _log.Write(writer.WrittenSpan);
                _log.Flush(flushToDisk: true);
                lock (_gate)
                {
                    _durableEnd = _log.Position;
                }
                foreach (Pending p in batch)
                {
                    p.Done.TrySetResult(p.Lsn);
                }
            }
            catch (Exception ex)
            {
                // Cut off whatever part of the batch reached the file, so later records are not stranded behind it.
                try
                {
                    long good;
                    lock (_gate)
                    {
                        good = _durableEnd;
                    }
                    _log.SetLength(good);
                    _log.Position = good;
                }
                catch
                {
                }
                foreach (Pending p in batch)
                {
                    p.Done.TrySetException(ex);
                }
            }
        }
    }

    public async IAsyncEnumerable<JournalRecord> ReplayAsync(
        long fromLsn,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        long floor;
        long end;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            floor = Math.Max(fromLsn, _checkpointLsn + 1);
            end = _durableEnd;
        }

        // A separate read handle, so replay never moves the append position.
        using var reader = new FileStream(_log.Name, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, FileOptions.SequentialScan);
        var records = new List<JournalRecord>();
        Scan(reader, r =>
        {
            if (r.Lsn >= floor)
            {
                records.Add(r);
            }
        }, end);

        foreach (JournalRecord r in records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return r;
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public ValueTask CheckpointAsync(long lsn, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (lsn <= _checkpointLsn)
            {
                return ValueTask.CompletedTask;
            }
            if (lsn >= _nextLsn)
            {
                throw new ArgumentOutOfRangeException(nameof(lsn), $"LSN {lsn} has not been written yet.");
            }

            string tmp = _checkpointPath + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                Span<byte> buf = stackalloc byte[12];
                BinaryPrimitives.WriteInt64LittleEndian(buf, lsn);
                BinaryPrimitives.WriteUInt32LittleEndian(buf[8..], Crc32C.Compute(buf[..8]));
                fs.Write(buf);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, _checkpointPath, overwrite: true);
            _checkpointLsn = lsn;
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return ValueTask.CompletedTask;
            }
            _disposed = true;
        }
        _log.Dispose();
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Creates the journal folder so that only the current user (and SYSTEM, on Windows) can open it.
    /// The journal names every file the user changes, which other local users have no reason to see.
    /// A folder that already exists keeps the access rules it has.
    /// </summary>
    internal static void CreatePrivateDirectory(string directory)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new System.Security.AccessControl.DirectorySecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            const System.Security.AccessControl.InheritanceFlags inherit =
                System.Security.AccessControl.InheritanceFlags.ContainerInherit | System.Security.AccessControl.InheritanceFlags.ObjectInherit;
            using System.Security.Principal.WindowsIdentity me = System.Security.Principal.WindowsIdentity.GetCurrent();
            foreach (System.Security.Principal.SecurityIdentifier sid in new[]
            {
                me.User!,
                new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.LocalSystemSid, null),
            })
            {
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    sid,
                    System.Security.AccessControl.FileSystemRights.FullControl,
                    inherit,
                    System.Security.AccessControl.PropagationFlags.None,
                    System.Security.AccessControl.AccessControlType.Allow));
            }
            string? parent = Path.GetDirectoryName(Path.GetFullPath(directory));
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }
            new DirectoryInfo(directory).Create(security);
            return;
        }

        Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    private static long ReadCheckpoint(string path)
    {
        if (!File.Exists(path))
        {
            return 0;
        }
        byte[] buf = File.ReadAllBytes(path);
        if (buf.Length != 12 || BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(8)) != Crc32C.Compute(buf.AsSpan(0, 8)))
        {
            // A damaged checkpoint only costs replaying more records, so start from the beginning.
            return 0;
        }
        return BinaryPrimitives.ReadInt64LittleEndian(buf);
    }

    /// <summary>Reads records from just after the header until the first bad one. Returns where good data ends and the last LSN.</summary>
    private static void ValidateHeader(Stream log, string name)
    {
        Span<byte> header = stackalloc byte[HeaderBytes];
        log.Position = 0;
        if (log.ReadAtLeast(header, HeaderBytes, throwOnEndOfStream: false) != HeaderBytes ||
            !header[..4].SequenceEqual(Magic) ||
            BinaryPrimitives.ReadInt32LittleEndian(header[4..]) != FormatVersion)
        {
            throw new InvalidDataException($"'{name}' is not a Hydrant sync journal of a supported version.");
        }
    }

    /// <summary>
    /// Reads a log image the way <see cref="Open"/> does, without touching the disk: checks the header, then returns
    /// the records up to the first damaged one. For tests that fuzz the parser.
    /// </summary>
    internal static List<JournalRecord> ParseLog(Stream log)
    {
        ValidateHeader(log, "log");
        var records = new List<JournalRecord>();
        Scan(log, records.Add);
        return records;
    }

    private static (long GoodEnd, long LastLsn) Scan(Stream fs, Action<JournalRecord>? onRecord, long limit = -1)
    {
        long end = limit >= 0 ? limit : fs.Length;
        long pos = HeaderBytes;
        long lastLsn = 0;
        Span<byte> head = stackalloc byte[RecordHeaderBytes];
        byte[] payload = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            while (pos + RecordHeaderBytes <= end)
            {
                fs.Position = pos;
                if (fs.ReadAtLeast(head, RecordHeaderBytes, throwOnEndOfStream: false) != RecordHeaderBytes)
                {
                    break;
                }
                int len = BinaryPrimitives.ReadInt32LittleEndian(head);
                uint crc = BinaryPrimitives.ReadUInt32LittleEndian(head[4..]);
                if (len <= 0 || len > MaxPayloadBytes || pos + RecordHeaderBytes + len > end)
                {
                    break;
                }
                if (payload.Length < len)
                {
                    ArrayPool<byte>.Shared.Return(payload);
                    payload = ArrayPool<byte>.Shared.Rent(len);
                }
                Span<byte> body = payload.AsSpan(0, len);
                if (fs.ReadAtLeast(body, len, throwOnEndOfStream: false) != len || Crc32C.Compute(body) != crc)
                {
                    break;
                }
                if (!TryReadPayload(body, out JournalRecord? record) || record.Lsn <= lastLsn)
                {
                    break;
                }
                lastLsn = record.Lsn;
                onRecord?.Invoke(record);
                pos += RecordHeaderBytes + len;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
        return (pos, lastLsn);
    }

    private static void WriteRecord(ArrayBufferWriter<byte> writer, JournalRecord r)
    {
        int payloadLen = 8 + 1 + 8 + 8
            + StringBytes(r.Path) + StringBytes(r.OtherPath) + StringBytes(r.Version.Value) + StringBytes(r.Detail);
        if (payloadLen > MaxPayloadBytes)
        {
            throw new ArgumentException("Journal record is larger than 1 MiB.", nameof(r));
        }

        Span<byte> span = writer.GetSpan(RecordHeaderBytes + payloadLen)[..(RecordHeaderBytes + payloadLen)];
        Span<byte> body = span[RecordHeaderBytes..];
        int p = 0;
        BinaryPrimitives.WriteInt64LittleEndian(body[p..], r.Lsn); p += 8;
        body[p++] = (byte)r.Kind;
        BinaryPrimitives.WriteInt64LittleEndian(body[p..], r.TimestampUtcTicks); p += 8;
        BinaryPrimitives.WriteInt64LittleEndian(body[p..], r.Version.Size); p += 8;
        p += WriteString(body[p..], r.Path);
        p += WriteString(body[p..], r.OtherPath);
        p += WriteString(body[p..], r.Version.Value);
        p += WriteString(body[p..], r.Detail);

        BinaryPrimitives.WriteInt32LittleEndian(span, payloadLen);
        BinaryPrimitives.WriteUInt32LittleEndian(span[4..], Crc32C.Compute(body));
        writer.Advance(RecordHeaderBytes + payloadLen);
    }

    private static int StringBytes(string? s) => 4 + (s is null ? 0 : Encoding.UTF8.GetByteCount(s));

    private static int WriteString(Span<byte> dest, string? s)
    {
        if (s is null)
        {
            BinaryPrimitives.WriteInt32LittleEndian(dest, -1);
            return 4;
        }
        int n = Encoding.UTF8.GetBytes(s, dest[4..]);
        BinaryPrimitives.WriteInt32LittleEndian(dest, n);
        return 4 + n;
    }

    private static bool TryReadPayload(ReadOnlySpan<byte> body, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out JournalRecord? record)
    {
        record = null;
        if (body.Length < 25)
        {
            return false;
        }
        long lsn = BinaryPrimitives.ReadInt64LittleEndian(body);
        byte kind = body[8];
        long ts = BinaryPrimitives.ReadInt64LittleEndian(body[9..]);
        long size = BinaryPrimitives.ReadInt64LittleEndian(body[17..]);
        int p = 25;
        if (!Enum.IsDefined((JournalRecordKind)kind) ||
            !TryReadString(body, ref p, out string? path) || path is null ||
            !TryReadString(body, ref p, out string? other) ||
            !TryReadString(body, ref p, out string? version) ||
            !TryReadString(body, ref p, out string? detail) ||
            p != body.Length)
        {
            return false;
        }
        record = new JournalRecord(lsn, (JournalRecordKind)kind, path, other, new RemoteVersion(version!, size), detail, ts);
        return true;
    }

    private static bool TryReadString(ReadOnlySpan<byte> body, ref int p, out string? value)
    {
        value = null;
        if (p + 4 > body.Length)
        {
            return false;
        }
        int n = BinaryPrimitives.ReadInt32LittleEndian(body[p..]);
        p += 4;
        if (n == -1)
        {
            return true;
        }
        if (n < 0 || p + n > body.Length)
        {
            return false;
        }
        value = Encoding.UTF8.GetString(body.Slice(p, n));
        p += n;
        return true;
    }

    private sealed class Pending(JournalRecord record)
    {
        public JournalRecord Record { get; } = record;

        public long Lsn { get; set; }

        public TaskCompletionSource<long> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
