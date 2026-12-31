using System.Collections.Concurrent;
using System.Runtime.Versioning;
using System.Text.Json;
using Hydrant.Core;
using Hydrant.Interop;

namespace Hydrant.Cli;

[SupportedOSPlatform("windows10.0.16299")]
internal sealed class ActiveMountSession : IDisposable
{
    public required string SyncRoot { get; init; }
    public required string Kind { get; init; }
    public required string Source { get; init; }
    public required CF_HYDRATION_POLICY_PRIMARY Policy { get; init; }
    public required HydrateMode Mode { get; init; }
    public required bool LazyTree { get; init; }
    public required bool ValidateData { get; init; }
    public required HydrationTraceLog Trace { get; init; }
    public required CfSyncProvider Provider { get; init; }
    public SparseNvmeCacheBlobStore? Cache { get; init; }
    public AdaptivePrefetchBlobStore? Prefetcher { get; init; }
    public QuotaEvictionWatcher? Quota { get; init; }
    public LiveTuiDashboard? Tui { get; init; }
    public HopTimingTracker? Timing { get; init; }
    public ShellMountBinding? ShellBinding { get; init; }
    public IDisposable? OwnedBackend { get; init; }
    public ChangeJournalRecorder? JournalRecorder { get; init; }
    public UsnBackstopTimer? UsnBackstop { get; init; }
    public FileSyncJournal? Journal { get; init; }
    public IDisposable? Sync { get; init; }

    public MountSummaryDto ToSummary() => new()
    {
        SyncRoot = SyncRoot,
        Kind = Kind,
        Source = Source,
        Policy = Policy.ToString(),
        Mode = Mode.ToString(),
        LazyTree = LazyTree,
        ValidateData = ValidateData,
        RequestedBytes = Trace.TotalRequestedBytes,
        TransferredBytes = Trace.TotalTransferredBytes,
        CancelledBytesSkipped = Trace.TotalCancelledBytesSkipped,
        Failures = Trace.TotalFailures,
        CacheHits = Cache?.Hits ?? 0,
        CacheMisses = Cache?.Misses ?? 0,
        QuotaEvictions = Quota?.Evictions ?? 0,
        ValidatedChunks = Provider.Verifier.VerifiedChunks,
        DriveLetter = ShellBinding?.DriveLetter,
        IconPath = ShellBinding?.IconResource,
        Label = ShellBinding?.Label,
    };

    public int DehydrateAll()
        => Quota?.DehydrateAll()
           ?? new QuotaEvictionWatcher(SyncRoot, long.MaxValue, Timeout.InfiniteTimeSpan).DehydrateAll();

    public void Dispose()
    {
        Tui?.Dispose();
        ShellBinding?.Dispose();
        Quota?.Dispose();
        Provider.Dispose();
        // The provider no longer raises changes; write what is queued, then close the journal.
        Sync?.Dispose();
        UsnBackstop?.Dispose();
        JournalRecorder?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Journal?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        Trace.Dispose();
        Prefetcher?.Dispose();
        OwnedBackend?.Dispose();
    }
}

/// <summary>
/// Multi-mount supervisor shared by interactive CLI mounts, <c>hydrant daemon</c>, and <c>hydrant service</c>.
/// Manages 0..N concurrent <see cref="ActiveMountSession"/> instances and answers IPC commands over <c>\\.\pipe\hydrant-ctl</c>.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal sealed class MultiMountHost : IControlPlaneHandler, IDisposable
{
    private readonly ConcurrentDictionary<string, ActiveMountSession> _mounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private readonly CancellationTokenSource _stopCts;
    private readonly ControlPlaneServer _ipc;

    public CancellationToken StopToken => _stopCts.Token;
    public int Count => _mounts.Count;
    public IEnumerable<ActiveMountSession> Sessions => _mounts.Values;

    public MultiMountHost(string pipeName, CancellationToken externalStop = default)
    {
        _stopCts = CancellationTokenSource.CreateLinkedTokenSource(externalStop);
        _ipc = new ControlPlaneServer(this, pipeName);
    }

    public void AddSession(ActiveMountSession session)
    {
        string key = Path.GetFullPath(session.SyncRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (!_mounts.TryAdd(key, session))
        {
            session.Dispose();
            throw new InvalidOperationException($"Sync root '{key}' is already mounted in this Hydrant daemon.");
        }
    }

    public DaemonStatusDto GetStatus() => new()
    {
        Version = Program.VersionString,
        UptimeSeconds = (long)(DateTimeOffset.UtcNow - _startedUtc).TotalSeconds,
        ActiveMountCount = _mounts.Count,
        Mounts = _mounts.Values.OrderBy(m => m.SyncRoot, StringComparer.OrdinalIgnoreCase).Select(m => m.ToSummary()).ToList(),
    };

    public ControlActionDto AddMount(string[] commandAndArgs)
    {
        if (commandAndArgs.Length < 2)
        {
            return new ControlActionDto
            {
                Ok = false,
                Action = "mount-add",
                Message = "Expected mount subcommand and arguments (e.g. mount <store> <syncRoot>).",
            };
        }

        try
        {
            ActiveMountSession session = Program.CreateMountSession(commandAndArgs[0], commandAndArgs[1..], allowTui: false);
            AddSession(session);
            return new ControlActionDto
            {
                Ok = true,
                Action = "mount-add",
                Message = $"Mounted '{session.SyncRoot}' ({session.Kind} -> {session.Source}).",
            };
        }
        catch (Exception ex)
        {
            return new ControlActionDto
            {
                Ok = false,
                Action = "mount-add",
                Message = ex.Message,
            };
        }
    }

    public ControlActionDto RemoveMount(string syncRoot, bool unregister)
    {
        if (string.IsNullOrWhiteSpace(syncRoot))
        {
            return new ControlActionDto { Ok = false, Action = "mount-remove", Message = "Missing syncRoot path." };
        }

        string key = Path.GetFullPath(syncRoot).TrimEnd(Path.DirectorySeparatorChar);
        if (!_mounts.TryRemove(key, out ActiveMountSession? session))
        {
            return new ControlActionDto { Ok = false, Action = "mount-remove", Message = $"No active mount found at '{key}'." };
        }

        session.Dispose();
        if (unregister)
        {
            try
            {
                CfSyncProvider.Unregister(key);
            }
            catch (Exception ex)
            {
                return new ControlActionDto
                {
                    Ok = true,
                    Action = "mount-remove",
                    Message = $"Disconnected '{key}', but unregister returned: {ex.Message}",
                };
            }
        }

        return new ControlActionDto
        {
            Ok = true,
            Action = "mount-remove",
            Message = unregister ? $"Disconnected and unregistered '{key}'." : $"Disconnected '{key}'.",
        };
    }

    public ControlActionDto DehydrateAll()
    {
        int total = 0;
        foreach (ActiveMountSession session in _mounts.Values)
        {
            total += session.DehydrateAll();
        }
        return new ControlActionDto
        {
            Ok = true,
            Action = "dehydrate-all",
            Message = $"Dehydrated {total} placeholder(s) across {_mounts.Count} active mount(s).",
        };
    }

    public ControlActionDto RequestStop()
    {
        _stopCts.Cancel();
        return new ControlActionDto
        {
            Ok = true,
            Action = "stop",
            Message = "Stopping Hydrant daemon.",
        };
    }

    public TimingReportDto GetTiming()
    {
        foreach (ActiveMountSession session in _mounts.Values)
        {
            if (session.Timing is not null)
            {
                return session.Timing.BuildReport();
            }
        }
        return new TimingReportDto { Enabled = false };
    }

    public void LoadConfigFile(string configPath)
    {
        string json = File.ReadAllText(configPath);
        MountConfigFileDto cfg = JsonSerializer.Deserialize(json, ControlPlaneJsonContext.Default.MountConfigFileDto)
            ?? throw new InvalidDataException($"Invalid mount config JSON in '{configPath}'.");

        foreach (MountEntryConfigDto entry in cfg.Mounts)
        {
            ActiveMountSession session = Program.CreateMountSession(entry.Command, entry.Args, allowTui: false);
            AddSession(session);
        }
    }

    public void WaitUntilStopped()
    {
        try
        {
            _stopCts.Token.WaitHandle.WaitOne();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void RequestLocalStop() => _stopCts.Cancel();

    public void Dispose()
    {
        _ipc.Dispose();
        foreach (var kv in _mounts)
        {
            if (_mounts.TryRemove(kv.Key, out ActiveMountSession? s))
            {
                s.Dispose();
            }
        }
        _stopCts.Dispose();
    }
}
