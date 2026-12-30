using System.Runtime.Versioning;
using Hydrant.Core;

namespace Hydrant.Cli;

/// <summary>
/// Runs the USN backstop once when a journaled mount starts, catching edits made while Hydrant was not running,
/// then once a minute for anything the Cloud Files notices missed.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class UsnBackstopTimer : IDisposable
{
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly UsnBackstop _backstop;
    private readonly Action<string>? _log;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    private UsnBackstopTimer(UsnBackstop backstop, Action<string>? log)
    {
        _backstop = backstop;
        _log = log;
        _loop = Task.Run(RunAsync);
    }

    public static UsnBackstopTimer? Start(string syncRoot, string journalDir, ISyncJournal journal, Action<string>? log)
    {
        UsnBackstop? backstop = UsnBackstop.Open(syncRoot, journalDir, journal, out string? why);
        if (backstop is null)
        {
            log?.Invoke($"USN backstop off: {why}. Changes are recorded from Cloud Files notices only.");
            return null;
        }
        log?.Invoke(backstop.Unprivileged
            ? "USN backstop on (unprivileged read)."
            : "USN backstop on.");
        return new UsnBackstopTimer(backstop, log);
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                UsnCatchUpResult r = await _backstop.CatchUpAsync(_cts.Token).ConfigureAwait(false);
                if (r.RescanNeeded)
                {
                    _log?.Invoke("USN backstop: the change journal wrapped or was recreated; a rescan of the sync root is recorded.");
                }
                else if (r.ChangesRecorded > 0)
                {
                    _log?.Invoke($"USN backstop recorded {r.ChangesRecorded} change(s).");
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"USN backstop pass failed: {ex.Message}");
            }
        }
        while (await WaitAsync(timer).ConfigureAwait(false));
    }

    private async Task<bool> WaitAsync(PeriodicTimer timer)
    {
        try
        {
            return await timer.WaitForNextTickAsync(_cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop.GetAwaiter().GetResult(); } catch { }
        _backstop.Dispose();
        _cts.Dispose();
    }
}
