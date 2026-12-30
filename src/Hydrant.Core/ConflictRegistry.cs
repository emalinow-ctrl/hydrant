using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Hydrant.Core;

public enum ConflictChoice : byte
{
    /// <summary>Your version wins: it replaces the remote one under the original name, and the conflict copy goes.</summary>
    KeepLocal,

    /// <summary>The remote version wins: the conflict copy holding your version is deleted, here and there.</summary>
    KeepRemote,

    /// <summary>Keep both files as they are and stop listing the conflict.</summary>
    KeepBoth,
}

public sealed record ConflictEntry(
    string Id,
    long DetectedUtcTicks,
    string Path,
    string? CopyPath,
    string Reason,
    string State)
{
    public const string Open = "open";

    public bool IsOpen => State == Open;
}

/// <summary>
/// The list of conflicts sync has found, kept in the journal directory as a small text file that is rewritten
/// whole on each change. The journal itself is compacted past checkpoints, so this is where conflicts outlive it.
/// </summary>
public sealed class ConflictRegistry
{
    public const string FileName = "conflicts.tsv";

    private readonly string _path;
    private readonly object _gate = new();
    private readonly List<ConflictEntry> _entries;

    private ConflictRegistry(string path, List<ConflictEntry> entries)
    {
        _path = path;
        _entries = entries;
    }

    public static ConflictRegistry Open(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        string path = System.IO.Path.Combine(directory, FileName);
        var entries = new List<ConflictEntry>();
        if (File.Exists(path))
        {
            foreach (string line in File.ReadAllLines(path, Encoding.UTF8))
            {
                if (TryParse(line, out ConflictEntry? e))
                {
                    entries.Add(e!);
                }
            }
        }
        return new ConflictRegistry(path, entries);
    }

    public IReadOnlyList<ConflictEntry> List(bool openOnly = true)
    {
        lock (_gate)
        {
            return [.. _entries.Where(e => !openOnly || e.IsOpen)];
        }
    }

    /// <summary>Records a conflict from a sync event. Returns the new entry, or null if the event is not a conflict.</summary>
    public ConflictEntry? Record(in SyncEvent e, DateTime utcNow)
    {
        if (e.Kind != SyncEventKind.Conflict)
        {
            return null;
        }
        long ticks = utcNow.ToUniversalTime().Ticks;
        string id = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{e.Path}\n{e.OtherPath}\n{ticks.ToString(CultureInfo.InvariantCulture)}")))[..8];
        var entry = new ConflictEntry(id, ticks, e.Path, e.OtherPath, e.Detail ?? string.Empty, ConflictEntry.Open);
        lock (_gate)
        {
            _entries.Add(entry);
            SaveLocked();
        }
        return entry;
    }

    /// <summary>
    /// Applies a choice to the local files and journals what changed, so the next sync round carries it to the
    /// remote. Every remote write that follows is still conditional; nothing is overwritten that was not seen.
    /// </summary>
    public async Task<ConflictEntry> ResolveAsync(string id, ConflictChoice choice, string syncRoot, ISyncJournal journal, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(journal);
        ConflictEntry entry;
        lock (_gate)
        {
            entry = _entries.FirstOrDefault(e => e.IsOpen && e.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"No open conflict with id '{id}'.");
            if (_entries.Count(e => e.IsOpen && e.Id.StartsWith(id, StringComparison.OrdinalIgnoreCase)) > 1)
            {
                throw new ArgumentException($"More than one open conflict starts with '{id}'. Give more of the id.", nameof(id));
            }
        }

        string root = System.IO.Path.GetFullPath(syncRoot);
        string Local(string rel) => System.IO.Path.Combine(root, rel.Replace('/', System.IO.Path.DirectorySeparatorChar));
        long now = DateTime.UtcNow.Ticks;
        string state;
        switch (choice)
        {
            case ConflictChoice.KeepLocal when entry.CopyPath is not null:
                if (!File.Exists(Local(entry.CopyPath)))
                {
                    throw new FileNotFoundException($"The conflict copy '{entry.CopyPath}' is no longer there.", Local(entry.CopyPath));
                }
                File.Move(Local(entry.CopyPath), Local(entry.Path), overwrite: true);
                await journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Write, entry.Path, null, RemoteVersion.None, "keep-local", now), cancellationToken).ConfigureAwait(false);
                await journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Delete, entry.CopyPath, null, RemoteVersion.None, "keep-local", now), cancellationToken).ConfigureAwait(false);
                state = "kept-local";
                break;
            case ConflictChoice.KeepLocal:
                // A delete that lost to a remote edit: delete it again, on purpose this time.
                if (File.Exists(Local(entry.Path)))
                {
                    File.Delete(Local(entry.Path));
                }
                await journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Delete, entry.Path, null, RemoteVersion.None, "keep-local", now), cancellationToken).ConfigureAwait(false);
                state = "kept-local";
                break;
            case ConflictChoice.KeepRemote:
                if (entry.CopyPath is not null)
                {
                    if (File.Exists(Local(entry.CopyPath)))
                    {
                        File.Delete(Local(entry.CopyPath));
                    }
                    await journal.AppendAsync(new JournalRecord(0, JournalRecordKind.Delete, entry.CopyPath, null, RemoteVersion.None, "keep-remote", now), cancellationToken).ConfigureAwait(false);
                }
                state = "kept-remote";
                break;
            case ConflictChoice.KeepBoth:
                state = "kept-both";
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(choice));
        }

        ConflictEntry resolved = entry with { State = state };
        lock (_gate)
        {
            int i = _entries.IndexOf(entry);
            if (i >= 0)
            {
                _entries[i] = resolved;
            }
            SaveLocked();
        }
        return resolved;
    }

    private void SaveLocked()
    {
        var sb = new StringBuilder();
        foreach (ConflictEntry e in _entries)
        {
            sb.Append(e.Id).Append('\t')
              .Append(e.DetectedUtcTicks.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(Escape(e.Path)).Append('\t')
              .Append(Escape(e.CopyPath ?? string.Empty)).Append('\t')
              .Append(Escape(e.Reason)).Append('\t')
              .Append(e.State).Append('\n');
        }
        string tmp = _path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(Encoding.UTF8.GetBytes(sb.ToString()));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, _path, overwrite: true);
    }

    internal static bool TryParse(string line, out ConflictEntry? entry)
    {
        entry = null;
        string[] f = line.Split('\t');
        if (f.Length != 6 || f[0].Length == 0 || !long.TryParse(f[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks))
        {
            return false;
        }
        string copy = Unescape(f[3]);
        entry = new ConflictEntry(f[0], ticks, Unescape(f[2]), copy.Length == 0 ? null : copy, Unescape(f[4]), f[5]);
        return true;
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("\t", "\\t").Replace("\n", "\\n").Replace("\r", "\\r");

    private static string Unescape(string s)
    {
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length)
            {
                char n = s[++i];
                sb.Append(n switch { 't' => '\t', 'n' => '\n', 'r' => '\r', _ => n });
            }
            else
            {
                sb.Append(s[i]);
            }
        }
        return sb.ToString();
    }
}
