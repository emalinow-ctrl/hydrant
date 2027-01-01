using System.Collections.Concurrent;
using System.Runtime.Versioning;
using Hydrant.Core;

namespace Hydrant.Cli;

/// <summary>
/// Marks synced files in sync, and tries again after later rounds for files that were open at the time.
/// </summary>
[SupportedOSPlatform("windows10.0.16299")]
internal sealed class PendingMarks(SyncPlaceholders placeholders, SyncStateStore state) : IDisposable
{
    private readonly ConcurrentDictionary<string, bool> _pending = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private Task _retry = Task.CompletedTask;

    /// <summary>
    /// Makes every version this folder was last synced to readable again, and queues files that are not marked yet,
    /// such as ones uploaded just before the last stop. Returns files that were edited or created while nothing was
    /// watching. A missing file is not reported: the mount puts its placeholder back, and it never means a delete.
    /// </summary>
    /// <param name="newFiles">Looks for new files too, which reads every folder.</param>
    public List<string> Seed(bool newFiles)
    {
        var changed = new List<string>();
        foreach ((string path, SyncedFile file) in state.Snapshot())
        {
            placeholders.MakeReadable(path, file.Remote);
            if (placeholders.LooksInSync(path))
            {
                continue;
            }
            var info = new FileInfo(placeholders.FullPath(path));
            if (info.Length == file.LocalSize && info.LastWriteTimeUtc.Ticks == file.LocalWriteTicks)
            {
                _pending[path] = true;
            }
            else
            {
                changed.Add(path);
            }
        }
        if (newFiles)
        {
            string root = placeholders.FullPath(string.Empty);
            var all = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (string full in Directory.EnumerateFiles(root, "*", all))
            {
                string path = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (!state.TryGet(path, out _) && !placeholders.LooksInSync(path))
                {
                    changed.Add(path);
                }
            }
        }
        return changed;
    }

    public void Mark(string path, SyncedFile file, long usn)
    {
        if (!TryMark(path, file, usn))
        {
            _pending[path] = true;
        }
    }

    /// <summary>Runs in the background: checking a large file's content must not hold up the next round.</summary>
    public void Retry()
    {
        if (_pending.IsEmpty || !_retry.IsCompleted)
        {
            return;
        }
        _retry = Task.Run(() =>
        {
            foreach (string path in _pending.Keys)
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }
                // Removed first, so a newer mark that fails meanwhile is not dropped with this one.
                _pending.TryRemove(path, out _);
                if (state.TryGet(path, out SyncedFile? file) && !TryMark(path, file, 0))
                {
                    _pending[path] = true;
                }
            }
        });
    }

    private bool TryMark(string path, SyncedFile file, long usn)
    {
        try
        {
            return placeholders.MarkInSync(path, file, usn, _stop.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stop.Cancel();
        _retry.GetAwaiter().GetResult();
        _stop.Dispose();
    }
}
