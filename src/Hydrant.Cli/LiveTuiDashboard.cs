using Hydrant.Core;

namespace Hydrant.Cli;

/// <summary>
/// Thin 4 Hz console driver wrapping <see cref="LiveTuiRenderer"/> for <c>hydrant mount* --tui</c>.
/// </summary>
internal sealed class LiveTuiDashboard : IDisposable
{
    private readonly LiveTuiRenderer _renderer;
    private readonly HydrationTraceLog _trace;
    private readonly SparseNvmeCacheBlobStore? _cache;
    private readonly string _policy;
    private readonly string _mode;
    private readonly DateTimeOffset _startedUtc = DateTimeOffset.UtcNow;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    public LiveTuiDashboard(
        LiveTuiRenderer renderer,
        HydrationTraceLog trace,
        string policy,
        string mode,
        SparseNvmeCacheBlobStore? cache = null)
    {
        _renderer = renderer;
        _trace = trace;
        _cache = cache;
        _policy = policy;
        _mode = mode;

        if (!Console.IsOutputRedirected)
        {
            try
            {
                Console.Clear();
                Console.CursorVisible = false;
            }
            catch (IOException)
            {
            }
        }

        _loop = Task.Run(() => RunAsync(_cts.Token));
    }

    private async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                Draw();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Draw()
    {
        bool ansi = !Console.IsOutputRedirected;
        string frame = _renderer.RenderFrame(
            _policy,
            _mode,
            DateTimeOffset.UtcNow - _startedUtc,
            _trace.TotalRequestedBytes,
            _trace.TotalTransferredBytes,
            _trace.TotalCancelledBytesSkipped,
            _trace.TotalFailures,
            barWidth: 32,
            ansi: ansi,
            cacheHits: _cache?.Hits ?? 0,
            cacheMisses: _cache?.Misses ?? 0,
            verifiedBlocks: HydrantMetrics.Shared.TotalVerifiedBlocks);

        if (ansi)
        {
            try
            {
                Console.SetCursorPosition(0, 0);
            }
            catch (IOException)
            {
            }
        }
        Console.Write(frame);
    }

    public void Dispose()
    {
        _cts.Cancel();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch
        {
        }
        _cts.Dispose();
        if (!Console.IsOutputRedirected)
        {
            try
            {
                Console.CursorVisible = true;
            }
            catch (IOException)
            {
            }
        }
    }
}
