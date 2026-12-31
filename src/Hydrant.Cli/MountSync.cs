using System.Runtime.Versioning;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

/// <summary>
/// Two-way sync for a mounted S3 sync root (<c>mount-s3 --sync</c>). A file closed after writing is uploaded
/// within a second or two, conditional on the version it was based on; remote changes are pulled on a timer.
/// Untouched placeholders are never downloaded or uploaded: the Cloud Files in-sync state says they are
/// unmodified copies of the remote.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal sealed class MountSync : IDisposable
{
    private readonly S3MutableStore _store;
    private readonly SyncEngine _engine;
    private readonly IChangeFeed _feed;
    private readonly ControlPlaneServer _control;
    private readonly ManualResetEventSlim _stopRequested;

    private MountSync(S3MutableStore store, SyncEngine engine, IChangeFeed feed, ControlPlaneServer control, ManualResetEventSlim stopRequested)
    {
        _store = store;
        _engine = engine;
        _feed = feed;
        _control = control;
        _stopRequested = stopRequested;
        _feed.Changed += OnChanged;
    }

    public static MountSync Start(
        string syncRoot,
        string journalDir,
        ISyncJournal journal,
        IChangeFeed changes,
        Uri endpoint,
        string bucket,
        string prefix,
        string region,
        string accessKey,
        string secretKey,
        string? sessionToken,
        string[] args,
        Action<string>? log)
    {
        string root = Path.GetFullPath(syncRoot);
        S3MutableStore store = S3MutableStore.Create(endpoint, bucket, prefix, region, accessKey, secretKey, sessionToken);
        try
        {
            if (!Program.HasFlag(args, "--skip-precondition-check") &&
                !store.VerifyPreconditionSupportAsync(default).GetAwaiter().GetResult())
            {
                throw new InvalidOperationException(
                    "This S3 server ignores conditional writes (If-None-Match / If-Match), so write-back could overwrite other people's changes. Mount without --sync, or use another server.");
            }

            var state = SyncStateStore.Open(journalDir);
            var conflicts = ConflictRegistry.Open(journalDir);
            var options = new UploadPipelineOptions
            {
                DeviceName = Program.GetStringOption(args, "--device", Environment.MachineName),
                MaxParallelFiles = Math.Clamp(Program.GetIntOption(args, "--parallel-files", 32), 1, 128),
                MaxParallelParts = Math.Clamp(Program.GetIntOption(args, "--parallel-parts", 8), 1, 16),
                MaxBufferedBytes = Math.Clamp(Program.GetIntOption(args, "--max-buffer-mb", 32), 8, 4096) * 1024L * 1024,
                IsInSync = rel => IsUnmodifiedPlaceholder(Path.Combine(root, rel.Replace('/', Path.DirectorySeparatorChar))),
            };
            if (state.Count == 0)
            {
                journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, string.Empty, null, RemoteVersion.None, "mount", DateTime.UtcNow.Ticks), default)
                    .AsTask().GetAwaiter().GetResult();
            }

            var engine = new SyncEngine(journal, store, store, state, root, options);
            engine.Progress += e => conflicts.Record(e, DateTime.UtcNow);
            if (log is not null)
            {
                engine.Progress += e =>
                {
                    if (e.Kind is SyncEventKind.Conflict or SyncEventKind.Failed)
                    {
                        log($"Sync {e.Kind.ToString().ToLowerInvariant()}: {e.Path}{(e.OtherPath is null ? string.Empty : " -> " + e.OtherPath)}. {e.Detail}");
                    }
                };
                engine.RoundFailed += ex => log($"Sync round failed: {ex.Message}");
            }

            string pipe = Program.GetStringOption(args, "--sync-pipe", SyncCommands.DefaultPipeName);
            // A stop through the sync pipe is ignored here: the mount's own controls end the session.
            var stopRequested = new ManualResetEventSlim();
            var control = new ControlPlaneServer(new SyncControlHost(root, journal, engine, conflicts, stopRequested), pipe);
            var sync = new MountSync(store, engine, changes, control, stopRequested);

            int seconds = Math.Clamp(Program.GetIntOption(args, "--sync-interval", 30), 1, 86_400);
            engine.Start(TimeSpan.FromSeconds(seconds));
            log?.Invoke($"Two-way sync on: changes upload when a file is closed; remote changes are checked every {seconds}s. Conflicts: hydrant conflicts --pipe {pipe}.");
            return sync;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    // Only a write-close, delete or rename starts an early round; the timer covers everything else.
    private void OnChanged(HostChange change) => _engine.RequestRound();

    /// <summary>True for a placeholder that Cloud Files reports in sync with no modified data.</summary>
    internal static bool IsUnmodifiedPlaceholder(string fullPath)
    {
        try
        {
            PlaceholderStatus s = PlaceholderInspector.Inspect(fullPath);
            return s.HasStandardInfo &&
                   s.StandardInfo.InSyncState == CF_IN_SYNC_STATE.CF_IN_SYNC_STATE_IN_SYNC &&
                   s.StandardInfo.ModifiedDataSize == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _feed.Changed -= OnChanged;
        _control.Dispose();
        _engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _store.Dispose();
        _stopRequested.Dispose();
    }
}
