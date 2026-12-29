namespace Hydrant.Core;

/// <summary>What happened to a file under the sync root, as the platform host saw it.</summary>
public enum HostChangeKind : byte
{
    /// <summary>The last handle closed and the file may have been written.</summary>
    Closed,

    /// <summary>The file was deleted.</summary>
    Deleted,

    /// <summary>The file was renamed or moved to <see cref="HostChange.NewRelativePath"/>.</summary>
    Renamed,
}

/// <summary>One change under the sync root. Paths are relative to the root and use '/' separators.</summary>
public readonly record struct HostChange(
    HostChangeKind Kind,
    string RelativePath,
    string? NewRelativePath,
    long TimestampUtcTicks);

/// <summary>Changes a platform host observes under its sync root. Consumers must return quickly.</summary>
public interface IChangeFeed
{
    event Action<HostChange>? Changed;
}

/// <summary>
/// A thread-safe <see cref="IChangeFeed"/> a host publishes to. <see cref="HasSubscribers"/> lets a host
/// skip resolving paths inside a kernel callback when nobody is listening.
/// </summary>
public sealed class ChangeFeed : IChangeFeed
{
    public event Action<HostChange>? Changed;

    public bool HasSubscribers => Changed is not null;

    public void Publish(in HostChange change) => Changed?.Invoke(change);
}

/// <summary>
/// Platform host plane: puts the engine's files on the local file system and reports what the user changes.
/// Windows uses the Cloud Files API today; WinFsp, FUSE and macOS File Provider hosts implement the same contract.
/// </summary>
public interface IVfsHost : IDisposable
{
    /// <summary>Full path of the sync root on the local machine.</summary>
    string RootPath { get; }

    /// <summary>Registers the sync root and creates placeholders for <paramref name="manifest"/>.</summary>
    void RegisterAndPopulate(StoreManifest manifest, bool skipExisting = true);

    /// <summary>Starts serving reads and reporting changes.</summary>
    void Connect();

    IChangeFeed Changes { get; }

    /// <summary>Normalizes a host path to the feed's relative form: '/' separators, no leading separator.</summary>
    static string NormalizeRelativePath(string path)
        => (path ?? string.Empty).Replace('\\', '/').TrimStart('/');
}
