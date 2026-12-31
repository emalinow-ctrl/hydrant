using System.Collections.Frozen;
using System.Runtime.CompilerServices;

namespace Hydrant.Core;

/// <summary>One object as a remote namespace reports it.</summary>
public sealed record RemoteEntry(string RelativePath, long Size, string ContentId, RemoteVersion Version);

/// <summary>A page of remote changes since a cursor. <see cref="NextCursor"/> resumes after this page.</summary>
public sealed record ChangePage(IReadOnlyList<RemoteEntry> Changed, IReadOnlyList<string> Deleted, string NextCursor);

/// <summary>
/// Storage plane, namespace side: what exists remotely and what changed. Kept apart from
/// <see cref="IBlobStore"/>, which only reads bytes, so listing and change polling can evolve per backend
/// (S3 list diff, Drive changes.list) without touching the read hot path.
/// </summary>
public interface IRemoteNamespace
{
    IAsyncEnumerable<RemoteEntry> ListAsync(string prefix, CancellationToken cancellationToken);

    ValueTask<RemoteEntry?> StatAsync(string relativePath, CancellationToken cancellationToken);

    /// <summary>Changes since <paramref name="cursor"/>; a null cursor returns everything as changed.</summary>
    ValueTask<ChangePage> ChangesSinceAsync(string? cursor, CancellationToken cancellationToken);
}

/// <summary>
/// <see cref="IRemoteNamespace"/> over a <see cref="StoreManifest"/> resolved at mount time, which is how every
/// backend lists today. It is a fixed snapshot: the first change page holds everything, later pages are empty.
/// Backends with real change feeds replace this in the sync phases.
/// </summary>
public sealed class ManifestRemoteNamespace : IRemoteNamespace
{
    public const string SnapshotCursor = "snapshot";

    private readonly RemoteEntry[] _entries;
    private readonly FrozenDictionary<string, RemoteEntry> _byPath;

    public ManifestRemoteNamespace(StoreManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        _entries = manifest.Files
            .Select(f => new RemoteEntry(
                f.RelativePath.Replace('\\', '/'),
                f.Size,
                f.Sha256Hex,
                new RemoteVersion(f.Sha256Hex, f.Size)))
            .ToArray();
        // NTFS paths are case-insensitive, so lookups are too.
        _byPath = _entries
            .GroupBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToFrozenDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    public async IAsyncEnumerable<RemoteEntry> ListAsync(
        string prefix,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        string p = (prefix ?? string.Empty).Replace('\\', '/');
        foreach (RemoteEntry e in _entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (e.RelativePath.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            {
                yield return e;
            }
        }
        await Task.CompletedTask.ConfigureAwait(false);
    }

    public ValueTask<RemoteEntry?> StatAsync(string relativePath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        return ValueTask.FromResult(_byPath.TryGetValue(relativePath.Replace('\\', '/'), out RemoteEntry? e) ? e : null);
    }

    public ValueTask<ChangePage> ChangesSinceAsync(string? cursor, CancellationToken cancellationToken)
    {
        IReadOnlyList<RemoteEntry> changed = cursor is null ? _entries : [];
        return ValueTask.FromResult(new ChangePage(changed, [], SnapshotCursor));
    }
}
