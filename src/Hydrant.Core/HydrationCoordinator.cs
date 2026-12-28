using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;

namespace Hydrant.Core;

/// <summary>
/// Concurrent range-exact Cloud Files hydration coordinator.
/// Tracks active demand per TransferKey as a canonical IntervalSet so overlapping FETCH_DATA
/// requests coalesce cleanly and strict sub-range CANCEL_FETCH_DATA requests cancel only the
/// abandoned slices while preserving still-needed sibling ranges and 4 KB / EOF alignment.
/// </summary>
public sealed class HydrationCoordinator : IAsyncDisposable
{
    private readonly IBlobStore _store;
    private readonly ICfExecutor _executor;
    private readonly HydrationTraceLog _trace;
    private readonly HopTimingTracker? _timing;
    private readonly long _maxChunkSize;
    private readonly bool _wholeFileBaseline;
    private readonly ConcurrentDictionary<long, FileHydrationState> _files = new();
    private readonly Channel<long> _workChannel = Channel.CreateUnbounded<long>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private readonly Task[] _workers;
    private readonly CancellationTokenSource _shutdownCts = new();
    private int _activeWorkCount;
    private TaskCompletionSource _idleTcs = CreateCompletedTcs();
    private readonly Lock _idleLock = new();

    public HydrationCoordinator(
        IBlobStore store,
        ICfExecutor executor,
        HydrationTraceLog trace,
        int maxConcurrency = 16,
        long maxChunkSize = RangeMath.DefaultChunkSize,
        bool wholeFileBaseline = false,
        HopTimingTracker? timing = null)
    {
        if (maxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        }
        if (maxChunkSize <= 0 || maxChunkSize % RangeMath.PageSize != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkSize));
        }

        _store = store;
        _executor = executor;
        _trace = trace;
        _timing = timing;
        _maxChunkSize = maxChunkSize;
        _wholeFileBaseline = wholeFileBaseline;

        _workers = new Task[maxConcurrency];
        for (int i = 0; i < maxConcurrency; i++)
        {
            _workers[i] = Task.Run(() => WorkerLoopAsync(_shutdownCts.Token));
        }
    }

    public void EnqueueFetch(HydrationRequest request)
    {
        long t0 = _timing is not null
            ? (request.CallbackEnteredTicks != 0 ? request.CallbackEnteredTicks : Stopwatch.GetTimestamp())
            : 0;
        var ctx = request.Context;
        long reqLength = request.RequiredLength;
        long reqOffset = request.RequiredOffset;

        ByteRange rawReq = ByteRange.FromOffsetLength(
            Math.Max(0, reqOffset),
            reqLength == RangeMath.CfEof ? Math.Max(0, ctx.FileSize - Math.Max(0, reqOffset)) : reqLength);

        ByteRange aligned = _wholeFileBaseline
            ? (ctx.FileSize > 0 ? new ByteRange(0, ctx.FileSize) : ByteRange.Empty)
            : RangeMath.AlignRequiredRange(reqOffset, reqLength, ctx.FileSize);

        _trace.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            _wholeFileBaseline ? HydrationEventKind.WholeFileFallback : HydrationEventKind.FetchRequested,
            ctx.RelativePath,
            ctx.TransferKey,
            rawReq,
            aligned,
            ctx.ProcessId,
            0,
            CloudStatus.STATUS_SUCCESS));

        if (ctx.FileSize == 0)
        {
            _executor.TransferData(ctx, 0, ReadOnlyMemory<byte>.Empty);
            return;
        }

        if (aligned.IsEmpty)
        {
            return;
        }

        bool shouldWake = false;
        FileHydrationState state;

        while (true)
        {
            state = _files.GetOrAdd(ctx.TransferKey, key => new FileHydrationState(key, ctx));
            state.Sync.Enter();
            if (!state.Retired &&
                (state.LatestContext is null ||
                 string.Equals(state.LatestContext.Sha256Hex, ctx.Sha256Hex, StringComparison.OrdinalIgnoreCase)))
            {
                break; // Keep holding state.Sync; released in the finally below.
            }

            // cldflt.sys reuses TransferKey values once a file's transfers end, so the same key
            // can arrive for a different file. Everything held under the old file (its demand,
            // in-flight reads and LatestContext) must be dropped, or its bytes get written into
            // the new file and the new file's own demand is never served.
            List<CancellationTokenSource>? staleClaims = null;
            string? stalePath = null;
            if (!state.Retired)
            {
                stalePath = state.LatestContext!.RelativePath;
                RetireLocked(state, out staleClaims);
            }
            state.Sync.Exit();

            _files.TryRemove(new KeyValuePair<long, FileHydrationState>(ctx.TransferKey, state));
            CancelAll(staleClaims);
            if (stalePath is not null)
            {
                _trace.Record(new HydrationEvent(
                    DateTimeOffset.UtcNow,
                    HydrationEventKind.CancelledSkip,
                    stalePath,
                    ctx.TransferKey,
                    ByteRange.Empty,
                    ByteRange.Empty,
                    ctx.ProcessId,
                    0,
                    CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED,
                    $"transfer key reused for {ctx.RelativePath}; dropped stale demand"));
            }
        }

        // The loop above exits holding state.Sync for a live state whose file matches ctx.
        try
        {
            // Check for out-of-order cancel matching this explicit RequestKey.
            if (ctx.RequestKey != 0 && state.PreCancelledRequestKeys.Remove(ctx.RequestKey))
            {
                _trace.Record(new HydrationEvent(
                    DateTimeOffset.UtcNow,
                    HydrationEventKind.CancelledSkip,
                    ctx.RelativePath,
                    ctx.TransferKey,
                    rawReq,
                    ByteRange.Empty,
                    ctx.ProcessId,
                    0,
                    CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED,
                    "pre-cancelled request key"));
                return;
            }

            state.LatestContext = ctx;
            if (ctx.RequestKey != 0)
            {
                state.LiveRequests[ctx.RequestKey] = new LiveRequest(ctx, aligned);
            }
            else
            {
                state.ZeroKeyDemand.Add(aligned);
            }
            state.FileSize = ctx.FileSize;
            state.ActiveDemand.Add(aligned);
            if (_timing is not null)
            {
                state.PendingCallbackTicks = t0;
                state.PendingEnqueuedTicks = Stopwatch.GetTimestamp();
            }

            // Schedule work if there is uncovered demand and we haven't already queued enough wakeups.
            if (!state.ActiveDemand.FindFirstUncovered(state.InFlight).IsEmpty)
            {
                shouldWake = true;
                IncrementActiveWork();
            }
        }
        finally
        {
            state.Sync.Exit();
        }

        if (shouldWake)
        {
            if (!_workChannel.Writer.TryWrite(ctx.TransferKey))
            {
                DecrementActiveWork();
            }
        }
    }

    public void Cancel(CancelRequest request)
    {
        var state = _files.GetOrAdd(request.TransferKey, key => new FileHydrationState(key, null));
        List<CancellationTokenSource>? toCancel = null;
        string path;
        uint pid;
        ByteRange snapped;
        long removedBytes = 0;

        lock (state.Sync)
        {
            path = state.LatestContext?.RelativePath ?? $"tk:{request.TransferKey}";
            pid = state.LatestContext?.ProcessId ?? 0;

            if (state.Retired ||
                (request.Sha256Hex is not null && state.LatestContext is not null &&
                 !string.Equals(state.LatestContext.Sha256Hex, request.Sha256Hex, StringComparison.OrdinalIgnoreCase)))
            {
                // A cancel for a file this TransferKey no longer belongs to; nothing of ours to cancel.
                snapped = ByteRange.Empty;
            }
            else if (state.LatestContext is null)
            {
                // Out-of-order cancel arrived before the matching FETCH_DATA callback.
                if (request.RequestKey != 0)
                {
                    state.PreCancelledRequestKeys.Add(request.RequestKey);
                }
                snapped = ByteRange.Empty;
            }
            else
            {
                snapped = RangeMath.SnapCancelInward(request.FileOffset, request.Length, state.FileSize);
                if (!snapped.IsEmpty)
                {
                    long before = state.ActiveDemand.TotalLength;
                    foreach (ByteRange abandoned in AbandonedByCancelLocked(state, request.RequestKey, snapped))
                    {
                        state.ActiveDemand.Subtract(abandoned);
                    }
                    long after = state.ActiveDemand.TotalLength;
                    removedBytes = Math.Max(0, before - after);

                    // Abort any in-flight store read whose entire chunk is no longer demanded.
                    for (int i = 0; i < state.InFlightClaims.Count; i++)
                    {
                        var claim = state.InFlightClaims[i];
                        if (!state.ActiveDemand.Overlaps(claim.Range))
                        {
                            toCancel ??= [];
                            toCancel.Add(claim.Cts);
                        }
                    }
                }
            }
        }

        if (toCancel is not null)
        {
            for (int i = 0; i < toCancel.Count; i++)
            {
                try
                {
                    toCancel[i].Cancel();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }

        ByteRange rawCancel = ByteRange.FromOffsetLength(
            Math.Max(0, request.FileOffset),
            request.Length == RangeMath.CfEof ? Math.Max(0, state.FileSize - Math.Max(0, request.FileOffset)) : request.Length);

        _trace.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.CancelRequested,
            path,
            request.TransferKey,
            rawCancel,
            snapped,
            pid,
            0,
            CloudStatus.STATUS_SUCCESS,
            removedBytes > 0 ? $"removed={removedBytes}B" : "already-completed-or-subpage"));
    }

    public Task WaitForIdleAsync()
    {
        lock (_idleLock)
        {
            return _idleTcs.Task;
        }
    }

    private void IncrementActiveWork()
    {
        lock (_idleLock)
        {
            _activeWorkCount++;
            if (_activeWorkCount == 1)
            {
                _idleTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }
    }

    private void DecrementActiveWork()
    {
        TaskCompletionSource? toComplete = null;
        lock (_idleLock)
        {
            _activeWorkCount--;
            if (_activeWorkCount <= 0)
            {
                _activeWorkCount = 0;
                toComplete = _idleTcs;
            }
        }
        toComplete?.TrySetResult();
    }

    private async Task WorkerLoopAsync(CancellationToken shutdownToken)
    {
        try
        {
            await foreach (long transferKey in _workChannel.Reader.ReadAllAsync(shutdownToken).ConfigureAwait(false))
            {
                try
                {
                    await ProcessFileWorkAsync(transferKey, shutdownToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!shutdownToken.IsCancellationRequested)
                {
                    // Last line of defence: a worker must never die. ProcessFileWorkAsync already
                    // fails the reader for store and CfExecute errors; anything reaching here is a
                    // bug in planning, so record it and keep serving other files.
                    RecordWorkerFault(transferKey, ex);
                }
                finally
                {
                    DecrementActiveWork();
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ProcessFileWorkAsync(long transferKey, CancellationToken shutdownToken)
    {
        if (!_files.TryGetValue(transferKey, out FileHydrationState? state))
        {
            return;
        }

        // One worker per file at a time, transferring chunks in file order. The live torture run
        // left whole pages of zeros that cldflt.sys treated as hydrated in every run with parallel
        // per-file workers, and none in the run with one worker. Different files still hydrate in parallel.
        lock (state.Sync)
        {
            if (state.WorkerOwned)
            {
                return; // The owner loops until no demand is left, including what this wake-up was for.
            }
            state.WorkerOwned = true;
        }

        bool released = false;
        try
        {
            while (!shutdownToken.IsCancellationRequested)
            {
                InFlightClaim? claim = null;
                TransferContext? ctx = null;
                long hopT0 = 0;
                long hopT1 = 0;
                long hopT2 = 0;

                lock (state.Sync)
                {
                    ByteRange uncovered = state.ActiveDemand.FindFirstUncovered(state.InFlight);
                    if (state.Retired || uncovered.IsEmpty || state.LatestContext is null)
                    {
                        // Release ownership under the same lock that EnqueueFetch adds demand under,
                        // so new demand either is seen here or wakes a new owner.
                        state.WorkerOwned = false;
                        released = true;
                        return;
                    }

                    const long WholeFileChunkSize = 1_048_576L; // 1 MiB (4 KB aligned)
                    long chunkLen = _wholeFileBaseline
                        ? Math.Min(WholeFileChunkSize, uncovered.Length)
                        : Math.Min(_maxChunkSize, uncovered.Length);

                    // Ensure planned chunk satisfies 4 KB / EOF rules.
                    var chunk = new ByteRange(uncovered.Start, uncovered.Start + chunkLen);
                    RangeMath.ValidateTransferRange(chunk.Start, chunk.Length, state.FileSize);

                    var cts = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken);
                    claim = new InFlightClaim(chunk, cts);
                    state.InFlight.Add(chunk);
                    state.InFlightClaims.Add(claim);
                    ctx = state.LatestContext;
                    if (_timing is not null)
                    {
                        hopT2 = Stopwatch.GetTimestamp();
                        hopT0 = state.PendingCallbackTicks;
                        hopT1 = state.PendingEnqueuedTicks;
                        state.PendingCallbackTicks = 0;
                        state.PendingEnqueuedTicks = 0;
                    }
                }

                int claimLength = (int)claim.Range.Length;
                byte[] rentedBuffer = ArrayPool<byte>.Shared.Rent(claimLength);
                var sw = Stopwatch.StartNew();
                HttpTimingStamp? httpStamp = _timing is not null ? new HttpTimingStamp() : null;
                long hopT4 = 0;
                try
                {
                    int bytesRead;
                    try
                    {
                        if (httpStamp is not null)
                        {
                            HttpTimingStamp.Current = httpStamp;
                        }
                        bytesRead = await _store.ReadRangeAsync(
                            ctx.Sha256Hex,
                            claim.Range.Start,
                            rentedBuffer.AsMemory(0, claimLength),
                            claim.Cts.Token).ConfigureAwait(false);
                        if (_timing is not null)
                        {
                            hopT4 = Stopwatch.GetTimestamp();
                        }
                    }
                    catch (OperationCanceledException) when (claim.Cts.IsCancellationRequested && !shutdownToken.IsCancellationRequested)
                    {
                        // Hydrant itself aborted this read because CANCEL_FETCH_DATA removed all its demand.
                        sw.Stop();
                        _trace.Record(new HydrationEvent(
                            DateTimeOffset.UtcNow,
                            HydrationEventKind.CancelledSkip,
                            ctx.RelativePath,
                            ctx.TransferKey,
                            claim.Range,
                            ByteRange.Empty,
                            ctx.ProcessId,
                            sw.Elapsed.TotalMilliseconds,
                            CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED,
                            "aborted in-flight store read"));
                        continue;
                    }
                    catch (Exception ex) when (!shutdownToken.IsCancellationRequested)
                    {
                        // Any other store failure (a cloud error, an ordinary IOException, a timeout the
                        // store raised on its own) must fail the waiting readers. Before this, only
                        // CloudStoreException was handled and anything else killed the worker for good.
                        sw.Stop();
                        FailStillDemanded(state, ctx, claim.Range, ClassifyStoreFailure(ex), ex, sw.Elapsed.TotalMilliseconds);
                        continue;
                    }
                    finally
                    {
                        if (httpStamp is not null)
                        {
                            HttpTimingStamp.Current = null;
                        }
                    }

                    // Atomically snapshot and consume only the still-demanded sub-ranges right before transfer.
                    List<ByteRange> stillDemanded;
                    bool wasTrimmed;
                    lock (state.Sync)
                    {
                        stillDemanded = state.ActiveDemand.Intersect(claim.Range);
                        wasTrimmed = stillDemanded.Count > 1 ||
                            (stillDemanded.Count == 1 && stillDemanded[0] != claim.Range);

                        foreach (ByteRange slice in stillDemanded)
                        {
                            state.ActiveDemand.Subtract(slice);
                            state.ZeroKeyDemand.ClearRange(slice);
                        }
                    }

                    sw.Stop();

                    if (stillDemanded.Count == 0)
                    {
                        _trace.Record(new HydrationEvent(
                            DateTimeOffset.UtcNow,
                            HydrationEventKind.CancelledSkip,
                            ctx.RelativePath,
                            ctx.TransferKey,
                            claim.Range,
                            ByteRange.Empty,
                            ctx.ProcessId,
                            sw.Elapsed.TotalMilliseconds,
                            CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED,
                            "cancelled before CfExecute"));
                        continue;
                    }

                    if (wasTrimmed)
                    {
                        _trace.Record(new HydrationEvent(
                            DateTimeOffset.UtcNow,
                            HydrationEventKind.PartialCancelTrim,
                            ctx.RelativePath,
                            ctx.TransferKey,
                            claim.Range,
                            stillDemanded[0],
                            ctx.ProcessId,
                            sw.Elapsed.TotalMilliseconds,
                            CloudStatus.STATUS_SUCCESS,
                            $"remainingSlices={stillDemanded.Count}"));
                    }

                    foreach (ByteRange slice in stillDemanded)
                    {
                        List<(TransferContext Target, ByteRange Part)> targets;
                        lock (state.Sync)
                        {
                            targets = PlanDeliveryLocked(state, ctx, slice);
                        }

                        try
                        {
                            foreach (var (target, part) in targets)
                            {
                                int localOffset = (int)(part.Start - claim.Range.Start);
                                int localLength = (int)Math.Min(part.Length, Math.Max(0, bytesRead - localOffset));
                                if (localLength <= 0)
                                {
                                    continue;
                                }

                                int hr = _executor.TransferData(target, part.Start, rentedBuffer.AsMemory(localOffset, localLength));
                                long hopT5 = _timing is not null ? Stopwatch.GetTimestamp() : 0;
                                if (IsRequestGone(hr))
                                {
                                    lock (state.Sync)
                                    {
                                        state.LiveRequests.Remove(target.RequestKey);
                                    }
                                }

                                _trace.Record(new HydrationEvent(
                                    DateTimeOffset.UtcNow,
                                    hr >= 0 ? HydrationEventKind.Transferred : HydrationEventKind.TransferFailed,
                                    ctx.RelativePath,
                                    ctx.TransferKey,
                                    claim.Range,
                                    new ByteRange(part.Start, part.Start + localLength),
                                    target.ProcessId,
                                    sw.Elapsed.TotalMilliseconds,
                                    hr >= 0 ? CloudStatus.STATUS_SUCCESS : hr,
                                    IsRequestGone(hr) ? $"request {target.RequestKey} already gone" : null));

                                if (_timing is not null && hr >= 0)
                                {
                                    long hopT6 = Stopwatch.GetTimestamp();
                                    long t3 = httpStamp is not null && httpStamp.FirstByteTicks > hopT2
                                        ? httpStamp.FirstByteTicks
                                        : hopT2;
                                    double demandMs = hopT0 > 0 && hopT1 >= hopT0 ? HopTimingTracker.TicksToMs(hopT1 - hopT0) : 0;
                                    double wakeMs = hopT1 > 0 && hopT2 >= hopT1 ? HopTimingTracker.TicksToMs(hopT2 - hopT1) : 0;
                                    double ttfbMs = t3 > hopT2 ? HopTimingTracker.TicksToMs(t3 - hopT2) : 0;
                                    double bodyMs = hopT4 >= t3 ? HopTimingTracker.TicksToMs(hopT4 - t3) : 0;
                                    double cfExecMs = hopT5 >= hopT4 ? HopTimingTracker.TicksToMs(hopT5 - hopT4) : 0;
                                    double traceMs = hopT6 >= hopT5 ? HopTimingTracker.TicksToMs(hopT6 - hopT5) : 0;
                                    long startRef = hopT0 > 0 ? hopT0 : hopT2;
                                    double totalMs = HopTimingTracker.TicksToMs(hopT6 - startRef);

                                    _timing.Record(new HopTimingSample(
                                        demandMs,
                                        wakeMs,
                                        ttfbMs,
                                        bodyMs,
                                        cfExecMs,
                                        traceMs,
                                        totalMs,
                                        localLength));
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            // The slice is already out of ActiveDemand, so tell the kernel it failed
                            // rather than leave the readers waiting, and move on to the next slice.
                            FailSlice(state, ctx, claim.Range, slice, CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL, ex.Message, sw.Elapsed.TotalMilliseconds);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(rentedBuffer);
                    lock (state.Sync)
                    {
                        state.InFlight.Subtract(claim.Range);
                        state.InFlightClaims.Remove(claim);
                        PruneServedRequestsLocked(state);
                    }
                    claim.Cts.Dispose();
                }
            }
        }
        finally
        {
            if (!released)
            {
                lock (state.Sync)
                {
                    state.WorkerOwned = false;
                }
            }
        }
    }

    // HRESULT_FROM_WIN32(ERROR_CLOUD_FILE_REQUEST_CANCELED / _ABORTED): the RequestKey we sent is gone.
    private const int HrRequestCanceled = unchecked((int)0x8007018E);
    private const int HrRequestAborted = unchecked((int)0x8007018B);

    private static bool IsRequestGone(int hr) =>
        hr == HrRequestCanceled || hr == HrRequestAborted ||
        hr == CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED || hr == CloudStatus.STATUS_CLOUD_FILE_REQUEST_ABORTED;

    /// <summary>
    /// Store reads are shared between readers, but each FETCH_DATA request gets its own transfer of
    /// the bytes it asked for, under its own RequestKey. Sending one reader's bytes under another
    /// reader's key left the first reader waiting: in the live torture run those readers timed out,
    /// and the kernel failed others with ERROR_CLOUD_FILE_* and alignment errors. Bytes in the slice
    /// that no live request covers (a request without a key) go under the claim's context.
    /// </summary>
    private static List<(TransferContext Target, ByteRange Part)> PlanDeliveryLocked(
        FileHydrationState state,
        TransferContext claimContext,
        ByteRange slice)
    {
        var targets = new List<(TransferContext Target, ByteRange Part)>();
        var leftover = new IntervalSet();
        leftover.Add(slice);

        foreach (var live in state.LiveRequests.Values)
        {
            ByteRange part = live.Range.Intersect(slice);
            if (part.IsEmpty)
            {
                continue;
            }
            targets.Add((live.Context, part));
            leftover.Subtract(live.Range);
        }

        foreach (ByteRange rest in leftover.Snapshot())
        {
            targets.Add((claimContext, rest));
        }

        targets.Sort((x, y) => x.Part.CompareTo(y.Part));
        return targets;
    }

    /// <summary>
    /// The part of a cancelled range that no other live request still needs. CANCEL_FETCH_DATA is
    /// per request, but demand is a union across readers: subtracting the whole cancelled range
    /// used to take away bytes another reader was still waiting for, and that reader timed out.
    /// Real cldflt.sys sends RequestKey == 0 for FETCH_DATA / CANCEL_FETCH_DATA, so unkeyed
    /// demand is reference-counted per byte range: one cancel decrements the count by one and
    /// only abandons bytes whose count drops to zero.
    /// </summary>
    private static IReadOnlyList<ByteRange> AbandonedByCancelLocked(FileHydrationState state, long requestKey, ByteRange snapped)
    {
        var abandoned = new IntervalSet();
        if (requestKey == 0)
        {
            if (state.ZeroKeyDemand.IsEmpty)
            {
                return [snapped];
            }
            foreach (ByteRange dropped in state.ZeroKeyDemand.Decrement(snapped))
            {
                abandoned.Add(dropped);
            }
            foreach (var live in state.LiveRequests.Values)
            {
                abandoned.Subtract(live.Range);
            }
            return abandoned.Snapshot();
        }

        if (state.LiveRequests.TryGetValue(requestKey, out LiveRequest? cancelled) && snapped.Contains(cancelled.Range))
        {
            state.LiveRequests.Remove(requestKey);
        }

        abandoned.Add(snapped);
        foreach (var (key, live) in state.LiveRequests)
        {
            if (key != requestKey)
            {
                abandoned.Subtract(live.Range);
            }
        }
        state.ZeroKeyDemand.SubtractDemandedFrom(abandoned);
        return abandoned.Snapshot();
    }

    /// <summary>Forgets requests whose bytes are neither still demanded nor in flight.</summary>
    private static void PruneServedRequestsLocked(FileHydrationState state)
    {
        if (state.LiveRequests.Count == 0)
        {
            return;
        }

        List<long>? done = null;
        foreach (var (key, live) in state.LiveRequests)
        {
            if (!state.ActiveDemand.Overlaps(live.Range) && !state.InFlight.Overlaps(live.Range))
            {
                (done ??= []).Add(key);
            }
        }

        if (done is not null)
        {
            foreach (long key in done)
            {
                state.LiveRequests.Remove(key);
            }
        }
    }

    private static void RetireLocked(FileHydrationState state, out List<CancellationTokenSource>? claimsToCancel)
    {
        state.Retired = true;
        state.ActiveDemand.Clear();
        state.ZeroKeyDemand.Clear();
        state.LiveRequests.Clear();
        claimsToCancel = state.InFlightClaims.Count == 0 ? null : state.InFlightClaims.ConvertAll(c => c.Cts);
    }

    private static void CancelAll(List<CancellationTokenSource>? sources)
    {
        if (sources is null)
        {
            return;
        }
        foreach (var cts in sources)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static int ClassifyStoreFailure(Exception ex) => ex switch
    {
        CloudStoreException cloud => CloudStatus.NormalizeFailureStatus(cloud.CloudStatusCode),
        OperationCanceledException or TimeoutException => CloudStatus.STATUS_CLOUD_FILE_REQUEST_TIMEOUT,
        _ => CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL,
    };

    private void FailStillDemanded(
        FileHydrationState state,
        TransferContext ctx,
        ByteRange claimRange,
        int failStatus,
        Exception ex,
        double elapsedMs)
    {
        List<ByteRange> stillDemanded;
        lock (state.Sync)
        {
            stillDemanded = state.ActiveDemand.Intersect(claimRange);
            foreach (ByteRange slice in stillDemanded)
            {
                state.ActiveDemand.Subtract(slice);
                state.ZeroKeyDemand.ClearRange(slice);
            }
        }

        string note = ex is CloudStoreException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        foreach (ByteRange slice in stillDemanded)
        {
            FailSlice(state, ctx, claimRange, slice, failStatus, note, elapsedMs);
        }
    }

    private void FailSlice(FileHydrationState state, TransferContext ctx, ByteRange claimRange, ByteRange slice, int failStatus, string note, double elapsedMs)
    {
        try
        {
            List<(TransferContext Target, ByteRange Part)> targets;
            lock (state.Sync)
            {
                targets = PlanDeliveryLocked(state, ctx, slice);
            }
            foreach (var (target, part) in targets)
            {
                if (IsRequestGone(_executor.FailTransfer(target, part.Start, part.Length, failStatus)))
                {
                    lock (state.Sync)
                    {
                        state.LiveRequests.Remove(target.RequestKey);
                    }
                }
            }
        }
        catch (Exception failEx)
        {
            note = $"{note}; FailTransfer threw {failEx.GetType().Name}: {failEx.Message}";
        }

        _trace.Record(new HydrationEvent(
            DateTimeOffset.UtcNow,
            HydrationEventKind.TransferFailed,
            ctx.RelativePath,
            ctx.TransferKey,
            claimRange,
            slice,
            ctx.ProcessId,
            elapsedMs,
            failStatus,
            note));
    }

    private void RecordWorkerFault(long transferKey, Exception ex)
    {
        try
        {
            HydrantEventSource.Log.WorkerFault(transferKey, ex.GetType().Name, ex.Message);
            string path = _files.TryGetValue(transferKey, out FileHydrationState? state)
                ? state.LatestContext?.RelativePath ?? $"tk:{transferKey}"
                : $"tk:{transferKey}";
            _trace.Record(new HydrationEvent(
                DateTimeOffset.UtcNow,
                HydrationEventKind.TransferFailed,
                path,
                transferKey,
                ByteRange.Empty,
                ByteRange.Empty,
                0,
                0,
                CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL,
                $"worker recovered from {ex.GetType().Name}: {ex.Message}"));
        }
        catch
        {
            // A failing trace sink must not take the worker down either.
        }
    }

    public async ValueTask DisposeAsync()
    {
        _workChannel.Writer.TryComplete();
        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _shutdownCts.Dispose();
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private sealed record InFlightClaim(ByteRange Range, CancellationTokenSource Cts);

    private sealed record LiveRequest(TransferContext Context, ByteRange Range);

    private sealed class FileHydrationState(long transferKey, TransferContext? initialContext)
    {
        public long TransferKey { get; } = transferKey;
        public Lock Sync { get; } = new();
        public TransferContext? LatestContext { get; set; } = initialContext;
        public long FileSize { get; set; } = initialContext?.FileSize ?? 0;
        public IntervalSet ActiveDemand { get; } = new();
        public DemandCounter ZeroKeyDemand { get; } = new();
        public IntervalSet InFlight { get; } = new();
        public List<InFlightClaim> InFlightClaims { get; } = [];
        public HashSet<long> PreCancelledRequestKeys { get; } = [];
        public Dictionary<long, LiveRequest> LiveRequests { get; } = [];

        /// <summary>True while a worker is hydrating this file; other wake-ups for it return at once.</summary>
        public bool WorkerOwned { get; set; }

        /// <summary>Set when the TransferKey was reused for another file; this state must not transfer anything.</summary>
        public bool Retired { get; set; }

        public long PendingCallbackTicks { get; set; }
        public long PendingEnqueuedTicks { get; set; }
    }

    /// <summary>
    /// Sorted disjoint reference-counted byte intervals for unkeyed (RequestKey == 0) FETCH_DATA
    /// requests. Overlapping fetches increment the count; a CANCEL_FETCH_DATA decrements by one
    /// and returns only the sub-ranges whose count reaches zero.
    /// </summary>
    private sealed class DemandCounter
    {
        private readonly record struct Segment(long Start, long End, int Count);
        private readonly List<Segment> _segments = [];

        public bool IsEmpty => _segments.Count == 0;

        public void Add(ByteRange range)
        {
            if (range.IsEmpty)
            {
                return;
            }
            ApplyDelta(range, +1, dropped: null);
        }

        public List<ByteRange> Decrement(ByteRange range)
        {
            var dropped = new List<ByteRange>();
            if (range.IsEmpty || _segments.Count == 0)
            {
                return dropped;
            }
            ApplyDelta(range, -1, dropped);
            return dropped;
        }

        public void ClearRange(ByteRange range)
        {
            if (range.IsEmpty || _segments.Count == 0)
            {
                return;
            }
            var next = new List<Segment>(_segments.Count + 1);
            foreach (var seg in _segments)
            {
                if (seg.End <= range.Start || seg.Start >= range.End)
                {
                    next.Add(seg);
                    continue;
                }
                if (seg.Start < range.Start)
                {
                    next.Add(new Segment(seg.Start, range.Start, seg.Count));
                }
                if (seg.End > range.End)
                {
                    next.Add(new Segment(range.End, seg.End, seg.Count));
                }
            }
            _segments.Clear();
            _segments.AddRange(next);
        }

        public void SubtractDemandedFrom(IntervalSet target)
        {
            foreach (var seg in _segments)
            {
                target.Subtract(new ByteRange(seg.Start, seg.End));
            }
        }

        public void Clear() => _segments.Clear();

        private void ApplyDelta(ByteRange range, int delta, List<ByteRange>? dropped)
        {
            var next = new List<Segment>(_segments.Count + 3);
            long cursor = range.Start;

            foreach (var seg in _segments)
            {
                if (seg.End <= range.Start)
                {
                    AppendMerged(next, seg);
                    continue;
                }
                if (seg.Start >= range.End)
                {
                    if (delta > 0 && cursor < range.End)
                    {
                        AppendMerged(next, new Segment(cursor, range.End, delta));
                        cursor = range.End;
                    }
                    AppendMerged(next, seg);
                    continue;
                }

                // Gap before this segment inside [cursor, seg.Start)
                if (delta > 0 && cursor < seg.Start)
                {
                    AppendMerged(next, new Segment(cursor, seg.Start, delta));
                }

                // Left part of seg outside range
                if (seg.Start < range.Start)
                {
                    AppendMerged(next, new Segment(seg.Start, range.Start, seg.Count));
                }

                // Overlap [ovStart, ovEnd)
                long ovStart = Math.Max(seg.Start, range.Start);
                long ovEnd = Math.Min(seg.End, range.End);
                int newCount = seg.Count + delta;
                if (newCount > 0)
                {
                    AppendMerged(next, new Segment(ovStart, ovEnd, newCount));
                }
                else if (dropped is not null && seg.Count > 0)
                {
                    dropped.Add(new ByteRange(ovStart, ovEnd));
                }

                // Right part of seg outside range
                if (seg.End > range.End)
                {
                    AppendMerged(next, new Segment(range.End, seg.End, seg.Count));
                }

                cursor = Math.Max(cursor, ovEnd);
            }

            if (delta > 0 && cursor < range.End)
            {
                AppendMerged(next, new Segment(cursor, range.End, delta));
            }

            _segments.Clear();
            _segments.AddRange(next);
        }

        private static void AppendMerged(List<Segment> list, Segment seg)
        {
            if (seg.Start >= seg.End || seg.Count <= 0)
            {
                return;
            }
            if (list.Count > 0)
            {
                var last = list[^1];
                if (last.End == seg.Start && last.Count == seg.Count)
                {
                    list[^1] = new Segment(last.Start, seg.End, last.Count);
                    return;
                }
            }
            list.Add(seg);
        }
    }
}
