using System.Diagnostics;
using System.Text.Json;
using Hydrant.Core;

namespace Hydrant.Cli;

/// <summary>
/// <c>hydrant sync</c> keeps a plain folder and an S3 prefix in two-way sync; <c>hydrant conflicts</c> lists and
/// resolves what it could not merge; <c>hydrant subscribe</c> prints its events as they happen.
/// </summary>
internal static class SyncCommands
{
    public const string DefaultPipeName = "hydrant-sync";

    public static void PrintUsage()
    {
        Console.WriteLine("  hydrant sync <localDir> <endpointUrl> <bucket> --journal DIR [--prefix p/] [--region r] [--access-key K] [--secret-key S]");
        Console.WriteLine("               [--once] [--allow-empty] [--interval SECONDS] [--device NAME] [--parallel-files 32] [--parallel-parts 8] [--max-buffer-mb 20] [--pipe hydrant-sync]");
        Console.WriteLine("  hydrant conflicts [list|keep-local|keep-remote|keep-both] [id] [--pipe hydrant-sync | --journal DIR --root DIR] [--all]");
        Console.WriteLine("  hydrant subscribe [--pipe hydrant-sync]");
    }

    public static int Sync(string[] args)
    {
        if (args.Length < 3 || Program.FindOptionValue(args, "--journal") is not { } journalOpt)
        {
            Console.Error.WriteLine("Usage: hydrant sync <localDir> <endpointUrl> <bucket> --journal DIR [options]");
            return 1;
        }
        string root = Path.GetFullPath(args[0]);
        var endpoint = new Uri(args[1], UriKind.Absolute);
        string bucket = args[2];
        string journalDir = Path.GetFullPath(journalOpt);
        if (journalDir.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("The journal directory must be outside the folder being synced.");
            return 1;
        }
        string prefix = Program.GetStringOption(args, "--prefix", string.Empty);
        string region = Program.GetStringOption(args, "--region", Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1");
        string accessKey = Program.FindOptionValue(args, "--access-key") ?? Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID") ?? string.Empty;
        string secretKey = Program.FindOptionValue(args, "--secret-key") ?? Environment.GetEnvironmentVariable("AWS_SECRET_ACCESS_KEY") ?? string.Empty;
        string? sessionToken = Program.FindOptionValue(args, "--session-token") ?? Environment.GetEnvironmentVariable("AWS_SESSION_TOKEN");
        if (string.IsNullOrWhiteSpace(accessKey) || string.IsNullOrWhiteSpace(secretKey))
        {
            Console.Error.WriteLine("Missing S3 credentials. Pass --access-key/--secret-key or set AWS_ACCESS_KEY_ID/AWS_SECRET_ACCESS_KEY.");
            return 1;
        }
        var options = new UploadPipelineOptions
        {
            DeviceName = Program.GetStringOption(args, "--device", Environment.MachineName),
            MaxParallelFiles = Math.Clamp(Program.GetIntOption(args, "--parallel-files", 32), 1, 128),
            MaxParallelParts = Math.Clamp(Program.GetIntOption(args, "--parallel-parts", 8), 1, 16),
            MaxBufferedBytes = Math.Clamp(Program.GetIntOption(args, "--max-buffer-mb", 20), 5, 4096) * 1024L * 1024,
            AllowEmptyFolder = Program.HasFlag(args, "--allow-empty"),
        };

        using S3MutableStore store = S3MutableStore.Create(endpoint, bucket, prefix, region, accessKey, secretKey, sessionToken);
        if (!Program.HasFlag(args, "--skip-precondition-check") &&
            !store.VerifyPreconditionSupportAsync(default).GetAwaiter().GetResult())
        {
            Console.Error.WriteLine("This S3 server ignores conditional writes (If-None-Match / If-Match), so sync could overwrite other people's changes. Not starting.");
            return 2;
        }

        FileSyncJournal journal = FileSyncJournal.Open(journalDir);
        SyncStateStore state = SyncStateStore.Open(journalDir);
        ConflictRegistry conflicts = ConflictRegistry.Open(journalDir);
        try
        {
            // Every start compares the folder with the last sync, so changes made while nothing was running are sent. A
            // missing file then counts as deleted, and a folder that was moved away or is not mounted looks entirely deleted.
            bool missing = !Directory.Exists(root);
            if (state.Count > 0 && (missing || (!options.AllowEmptyFolder && UploadPipeline.IsEmpty(root))))
            {
                Console.Error.WriteLine(
                    $"'{root}' {(missing ? "is missing" : "has no files")}, but {state.Count} file(s) were synced there before. Not starting, because that would delete them from the bucket. " +
                    $"Put the folder back, or use a new --journal folder to download everything again.{(missing ? string.Empty : " If you did delete them all, pass --allow-empty.")}");
                return 2;
            }
            Directory.CreateDirectory(root);

            var engine = new SyncEngine(journal, store, store, state, root, options);
            engine.Progress += e => conflicts.Record(e, DateTime.UtcNow);

            if (Program.HasFlag(args, "--once"))
            {
                Rescan(journal);
                engine.Progress += PrintEvent;
                var sw = Stopwatch.StartNew();
                SyncRunResult r = engine.RunOnceAsync(default).GetAwaiter().GetResult();
                sw.Stop();
                engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
                using var self = Process.GetCurrentProcess();
                GCMemoryInfo gc = GC.GetGCMemoryInfo();
                Console.WriteLine(
                    $"Sync round: pulled {r.Pull.Pulled}, adopted {r.Pull.Adopted}, deleted here {r.Pull.DeletedLocal}, " +
                    $"uploaded {r.Push.Uploaded}, renamed {r.Push.Renamed}, deleted there {r.Push.Deleted}, skipped {r.Push.Skipped}, " +
                    $"conflicts {r.Pull.Conflicts + r.Push.Conflicts}, failed {r.Pull.Failed + r.Push.Failed}.");
                Console.WriteLine(
                    $"BENCH sync_seconds={sw.Elapsed.TotalSeconds:F3} bytes_up={r.Push.BytesSent} bytes_down={r.Pull.BytesReceived} " +
                    $"peak_working_set_mb={self.PeakWorkingSet64 / (1024.0 * 1024.0):F1} " +
                    $"peak_part_buffers_mb={engine.PeakBufferedBytes / (1024.0 * 1024.0):F1} " +
                    $"gc_heap_mb={gc.HeapSizeBytes / (1024.0 * 1024.0):F1} gc_committed_mb={gc.TotalCommittedBytes / (1024.0 * 1024.0):F1} " +
                    $"gc_allocated_mb={GC.GetTotalAllocatedBytes() / (1024.0 * 1024.0):F1} gen2_collections={GC.CollectionCount(2)}");
                foreach (string err in r.Pull.Errors.Concat(r.Push.Errors))
                {
                    Console.Error.WriteLine("  " + err);
                }
                return r.Pull.Failed + r.Push.Failed == 0 ? 0 : 1;
            }

            return RunContinuous(args, root, journal, engine, conflicts);
        }
        finally
        {
            journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    private static int RunContinuous(string[] args, string root, FileSyncJournal journal, SyncEngine engine, ConflictRegistry conflicts)
    {
        int seconds = Math.Clamp(Program.GetIntOption(args, "--interval", 30), 1, 86_400);
        string pipe = Program.GetStringOption(args, "--pipe", DefaultPipeName);
        using var stop = new ManualResetEventSlim();
        using var watcher = new FolderChangeWatcher(root, journal);
        Rescan(journal); // After the watcher is on, so nothing falls between the two.
        var host = new SyncControlHost(root, journal, engine, conflicts, stop);
        using var server = new ControlPlaneServer(host, pipe);

        engine.RoundCompleted += r =>
        {
            int n = r.Pull.Pulled + r.Push.Uploaded + r.Push.Deleted + r.Push.Renamed + r.Pull.DeletedLocal;
            if (n > 0 || r.Pull.Conflicts + r.Push.Conflicts > 0 || r.Pull.Failed + r.Push.Failed > 0)
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss} {n} change(s) synced, {r.Pull.Conflicts + r.Push.Conflicts} conflict(s), {r.Pull.Failed + r.Push.Failed} failure(s).");
            }
        };
        engine.RoundFailed += ex => Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss} Sync round failed: {ex.Message}");
        engine.Start(TimeSpan.FromSeconds(seconds));

        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Set();
        };
        Console.WriteLine($"Syncing '{root}' every {seconds}s. Events: hydrant subscribe --pipe {pipe}. Conflicts: hydrant conflicts --pipe {pipe}. Ctrl+C to stop.");
        stop.Wait();
        engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        return 0;
    }

    private static void Rescan(ISyncJournal journal)
        => journal.AppendAsync(new JournalRecord(0, JournalRecordKind.RescanNeeded, string.Empty, null, RemoteVersion.None, "start", DateTime.UtcNow.Ticks), default)
            .AsTask().GetAwaiter().GetResult();

    private static void PrintEvent(SyncEvent e)
    {
        string what = e.OtherPath is null ? e.Path : $"{e.Path} -> {e.OtherPath}";
        Console.WriteLine($"  {e.Kind.ToString().ToLowerInvariant(),-12} {what}{(e.Detail is null ? string.Empty : "  (" + e.Detail + ")")}");
    }

    public static int Conflicts(string[] args)
    {
        string verb = args.Length > 0 && !args[0].StartsWith("--", StringComparison.Ordinal) ? args[0].ToLowerInvariant() : "list";
        string? id = args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal) ? args[1] : null;
        ConflictChoice? choice = verb switch
        {
            "keep-local" => ConflictChoice.KeepLocal,
            "keep-remote" => ConflictChoice.KeepRemote,
            "keep-both" => ConflictChoice.KeepBoth,
            "list" => null,
            _ => throw new ArgumentException($"Unknown conflicts command '{verb}'. Use list, keep-local, keep-remote or keep-both."),
        };
        if (choice is not null && id is null)
        {
            Console.Error.WriteLine($"Usage: hydrant conflicts {verb} <id>");
            return 1;
        }

        string? journalDir = Program.FindOptionValue(args, "--journal");
        string? root = Program.FindOptionValue(args, "--root");
        if (journalDir is not null && root is not null)
        {
            return ConflictsOffline(Path.GetFullPath(journalDir), Path.GetFullPath(root), choice, id, Program.HasFlag(args, "--all"));
        }

        string pipe = Program.GetStringOption(args, "--pipe", DefaultPipeName);
        var req = choice is null
            ? new ControlRequestDto { Action = "conflicts" }
            : new ControlRequestDto { Action = "conflict-resolve", Args = [id!, verb] };
        string json;
        try
        {
            json = ControlPlaneServer.SendRequestAsync(req, pipe).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            Console.Error.WriteLine($"No sync is running on pipe '{pipe}'. Start one, or pass --journal DIR --root DIR while it is stopped.");
            return 1;
        }
        if (choice is null)
        {
            ConflictListDto? list = JsonSerializer.Deserialize(json, ControlPlaneJsonContext.Default.ConflictListDto);
            if (list is null || !list.Ok)
            {
                Console.Error.WriteLine(list?.Message ?? "No answer from the sync process.");
                return 1;
            }
            PrintConflicts(list.Conflicts);
            return 0;
        }
        ControlActionDto? result = JsonSerializer.Deserialize(json, ControlPlaneJsonContext.Default.ControlActionDto);
        Console.WriteLine(result?.Message ?? "No answer from the sync process.");
        return result?.Ok == true ? 0 : 1;
    }

    private static int ConflictsOffline(string journalDir, string root, ConflictChoice? choice, string? id, bool all)
    {
        ConflictRegistry registry = ConflictRegistry.Open(journalDir);
        if (choice is null)
        {
            PrintConflicts([.. registry.List(openOnly: !all).Select(ConflictDto.From)]);
            return 0;
        }
        FileSyncJournal journal;
        try
        {
            journal = FileSyncJournal.Open(journalDir);
        }
        catch (IOException)
        {
            Console.Error.WriteLine("The journal is in use by a running sync. Use --pipe to resolve through it.");
            return 1;
        }
        try
        {
            ConflictEntry done = registry.ResolveAsync(id!, choice.Value, root, journal, default).GetAwaiter().GetResult();
            Console.WriteLine(Describe(done));
            return 0;
        }
        finally
        {
            journal.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    internal static string Describe(ConflictEntry e) => e.State switch
    {
        "kept-local" => $"Kept your version of {e.Path}. The next sync round uploads it.",
        "kept-remote" => $"Kept the remote version of {e.Path}{(e.CopyPath is null ? "." : $" and removed {e.CopyPath}.")}",
        "kept-both" => $"Kept both {e.Path}{(e.CopyPath is null ? string.Empty : " and " + e.CopyPath)}.",
        _ => $"{e.Path}: {e.State}",
    };

    private static void PrintConflicts(List<ConflictDto> conflicts)
    {
        if (conflicts.Count == 0)
        {
            Console.WriteLine("No open conflicts.");
            return;
        }
        foreach (ConflictDto c in conflicts)
        {
            Console.WriteLine($"{c.Id}  {c.DetectedUtc}  {c.State,-11} {c.Path}{(c.CopyPath is null ? string.Empty : "  (your copy: " + c.CopyPath + ")")}");
            if (c.Reason.Length > 0)
            {
                Console.WriteLine($"          {c.Reason}");
            }
        }
    }

    public static int Subscribe(string[] args)
    {
        string pipe = Program.GetStringOption(args, "--pipe", DefaultPipeName);
        using var client = new System.IO.Pipes.NamedPipeClientStream(".", pipe, System.IO.Pipes.PipeDirection.InOut,
            System.IO.Pipes.PipeOptions.Asynchronous | System.IO.Pipes.PipeOptions.CurrentUserOnly);
        try
        {
            client.Connect(3000);
        }
        catch (TimeoutException)
        {
            Console.Error.WriteLine($"No sync is running on pipe '{pipe}'.");
            return 1;
        }
        byte[] req = System.Text.Encoding.UTF8.GetBytes("subscribe\n");
        client.Write(req);
        client.Flush();
        using var reader = new StreamReader(client);
        while (reader.ReadLine() is { } line)
        {
            Console.WriteLine(line);
        }
        return 0;
    }
}

/// <summary>Serves <c>conflicts</c>, <c>conflict-resolve</c>, <c>subscribe</c>, <c>status</c> and <c>stop</c> for a running sync.</summary>
internal sealed class SyncControlHost(string root, ISyncJournal journal, SyncEngine engine, ConflictRegistry conflicts, ManualResetEventSlim stop)
    : IControlPlaneHandler
{
    private readonly DateTime _started = DateTime.UtcNow;

    public DaemonStatusDto GetStatus() => new()
    {
        UptimeSeconds = (long)(DateTime.UtcNow - _started).TotalSeconds,
        ActiveMountCount = 0,
        Mounts = [new MountSummaryDto { SyncRoot = root, Kind = "sync", Mode = "two-way" }],
    };

    public ControlActionDto AddMount(string[] commandAndArgs) => new() { Ok = false, Action = "mount-add", Message = "This process only syncs a folder." };

    public ControlActionDto RemoveMount(string syncRoot, bool unregister) => new() { Ok = false, Action = "mount-remove", Message = "This process only syncs a folder." };

    public ControlActionDto DehydrateAll() => new() { Ok = false, Action = "dehydrate-all", Message = "This process only syncs a folder." };

    public ControlActionDto RequestStop()
    {
        stop.Set();
        return new ControlActionDto { Ok = true, Action = "stop", Message = "Stopping after the current round." };
    }

    public ConflictListDto ListConflicts() => new() { Conflicts = [.. conflicts.List().Select(ConflictDto.From)] };

    public ControlActionDto ResolveConflict(string id, string choice)
    {
        ConflictChoice? c = choice switch
        {
            "keep-local" => ConflictChoice.KeepLocal,
            "keep-remote" => ConflictChoice.KeepRemote,
            "keep-both" => ConflictChoice.KeepBoth,
            _ => null,
        };
        if (c is null)
        {
            return new ControlActionDto { Ok = false, Action = "conflict-resolve", Message = "Choose keep-local, keep-remote or keep-both." };
        }
        try
        {
            ConflictEntry done = conflicts.ResolveAsync(id, c.Value, root, journal, default).GetAwaiter().GetResult();
            return new ControlActionDto { Ok = true, Action = "conflict-resolve", Message = SyncCommands.Describe(done) };
        }
        catch (Exception ex) when (ex is KeyNotFoundException or ArgumentException or IOException)
        {
            return new ControlActionDto { Ok = false, Action = "conflict-resolve", Message = ex.Message };
        }
    }

    public IDisposable? SubscribeSyncEvents(Action<SyncEvent> onEvent)
    {
        engine.Progress += onEvent;
        return new Unsubscriber(() => engine.Progress -= onEvent);
    }

    private sealed class Unsubscriber(Action undo) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                undo();
            }
        }
    }
}

/// <summary>
/// Turns file system notifications for a plain folder into journal records. If the watcher's buffer overflows,
/// a rescan is recorded instead, so nothing is missed.
/// </summary>
/// <param name="root">The folder to watch.</param>
/// <param name="journal">Where changes are recorded.</param>
/// <param name="ignore">Files whose writes are not changes to send, such as placeholders Hydrant itself updated.</param>
/// <param name="recorded">Called after a change is in the journal.</param>
internal sealed class FolderChangeWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly string _root;
    private readonly ISyncJournal _journal;
    private readonly Func<string, bool>? _ignore;
    private readonly Action? _recorded;

    public FolderChangeWatcher(string root, ISyncJournal journal, Func<string, bool>? ignore = null, Action? recorded = null)
    {
        _root = root;
        _ignore = ignore;
        _recorded = recorded;
        _journal = journal;
        _watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        _watcher.Created += (_, e) => Append(JournalRecordKind.Write, e.FullPath, null);
        _watcher.Changed += (_, e) => Append(JournalRecordKind.Write, e.FullPath, null);
        _watcher.Deleted += (_, e) => Append(JournalRecordKind.Delete, e.FullPath, null);
        _watcher.Renamed += (_, e) => Append(JournalRecordKind.Rename, e.OldFullPath, e.FullPath);
        _watcher.Error += (_, _) => Append(JournalRecordKind.RescanNeeded, _root, null);
        _watcher.EnableRaisingEvents = true;
    }

    private void Append(JournalRecordKind kind, string full, string? otherFull)
    {
        string rel = Path.GetRelativePath(_root, full).Replace('\\', '/');
        string? other = otherFull is null ? null : Path.GetRelativePath(_root, otherFull).Replace('\\', '/');
        if (rel == ".")
        {
            rel = string.Empty;
        }
        if (kind == JournalRecordKind.Write && _ignore is not null && _ignore(rel))
        {
            return;
        }
        // Fire and forget: the journal groups concurrent appends, and a failure here is caught by the next rescan.
        _ = _journal.AppendAsync(new JournalRecord(0, kind, rel, other, RemoteVersion.None, "watch", DateTime.UtcNow.Ticks), default).AsTask()
            .ContinueWith(t =>
            {
                _ = t.Exception;
                _recorded?.Invoke();
            }, TaskContinuationOptions.ExecuteSynchronously);
    }

    public void Dispose() => _watcher.Dispose();
}
