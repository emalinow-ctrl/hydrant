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
/// Uses direct worker hand-off, pooled CTS reuse, adaptive sequential chunk sizing (64 KB -> 4 MB),
/// and pipelined parallel store fetches with strict in-order per-file transfers.
/// </summary>
public sealed class HydrationCoordinator : IAsyncDisposable
{
    public const long DefaultMaxSequentialChunkSize = 4L * 1024 * 1024; // 4 MiB
    public const int DefaultPipelineDepth = 8;

    private readonly IBlobStore _store;
    private readonly ICfExecutor _executor;
    private readonly HydrationTraceLog _trace;
    private readonly HopTimingTracker? _timing;
    private readonly int _maxConcurrency;
    private readonly long _maxChunkSize;
    private readonly long _maxSequentialChunkSize;
    private readonly int _pipelineDepth;
    private readonly bool _wholeFileBaseline;
    private readonly bool _sequentialReadAhead;
    private const long SequentialReadAheadMinRun = 1024 * 1024;
    private readonly bool _useDedicatedWorkers;
    private readonly ConcurrentDictionary<long, FileHydrationState> _files = new();
    private readonly Channel<long> _workChannel = Channel.CreateUnbounded<long>(
        new UnboundedChannelOptions { SingleReader = false, SingleWriter = false });
    private readonly ConcurrentQueue<FileHydrationState>? _dedicatedQueue;
    private readonly AutoResetEvent? _dedicatedWake;
    private readonly Thread[]? _dedicatedThreads;
    private readonly Task[] _workers;
    private readonly CancellationTokenSource _shutdownCts = new();
    private int _activeDirectWorkers;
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
        HopTimingTracker? timing = null,
        long maxSequentialChunkSize = 0,
        int pipelineDepth = DefaultPipelineDepth,
        bool useDedicatedWorkers = false,
        bool sequentialReadAhead = false)
    {
        if (maxConcurrency <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxConcurrency));
        }
        if (maxChunkSize <= 0 || maxChunkSize % RangeMath.PageSize != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxChunkSize));
        }
        if (maxSequentialChunkSize < maxChunkSize || maxSequentialChunkSize % RangeMath.PageSize != 0)
        {
            maxSequentialChunkSize = maxChunkSize;
        }

        _store = store;
        _executor = executor;
        _trace = trace;
        _timing = timing;
        _maxConcurrency = maxConcurrency;
        _maxChunkSize = maxChunkSize;
        _maxSequentialChunkSize = maxSequentialChunkSize;
        _pipelineDepth = Math.Clamp(pipelineDepth, 1, 16);
        _wholeFileBaseline = wholeFileBaseline;
        _sequentialReadAhead = sequentialReadAhead && maxSequentialChunkSize > maxChunkSize;
        _useDedicatedWorkers = useDedicatedWorkers;

        if (_useDedicatedWorkers)
        {
            _dedicatedQueue = new ConcurrentQueue<FileHydrationState>();
            _dedicatedWake = new AutoResetEvent(false);
            int threadCount = Math.Clamp(maxConcurrency, 1, 16);
            _dedicatedThreads = new Thread[threadCount];
            for (int i = 0; i < threadCount; i++)
            {
                var t = new Thread(DedicatedWorkerLoop)
                {
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal,
                    Name = $"HydrantWorker-{i}",
                };
                t.Start();
                _dedicatedThreads[i] = t;
            }
            _workers = [];
        }
        else
        {
            _workers = new Task[maxConcurrency];
            for (int i = 0; i < maxConcurrency; i++)
            {
                _workers[i] = Task.Run(() => WorkerLoopAsync(_shutdownCts.Token));
            }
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
        bool directDispatch = false;
        InFlightClaim? inlineClaim = null;
        long inlineT1 = 0;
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

        try
        {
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
            state.FileSize = ctx.FileSize;
            ByteRange requested = aligned;
            if (_sequentialReadAhead && !_wholeFileBaseline)
            {
                aligned = ExtendSequentialReadAheadLocked(state, aligned);
            }
            if (ctx.RequestKey != 0)
            {
                state.LiveRequests[ctx.RequestKey] = new LiveRequest(ctx, aligned, requested);
            }
            else
            {
                state.ZeroKeyDemand.Add(aligned);
            }
            state.ActiveDemand.Add(aligned);
            if (_timing is not null)
            {
                state.PendingCallbackTicks = t0;
                state.PendingEnqueuedTicks = Stopwatch.GetTimestamp();
            }

            if (!state.ActiveDemand.FindFirstUncovered(state.InFlight).IsEmpty)
            {
                if (_useDedicatedWorkers)
                {
                    if (!state.WorkerOwned &&
                        !state.InlineActive &&
                        state.InFlight.IsEmpty &&
                        state.LiveRequests.Count <= 1 &&
                        !_wholeFileBaseline &&
                        (aligned.Length <= 64 * 1024 || aligned.Start == 0 || aligned.Start == state.LastPlannedEnd) &&
                        aligned.Length <= Math.Max(_maxChunkSize, _maxSequentialChunkSize) &&
                        state.ActiveDemand.ContainsRange(aligned))
                    {
                        // Zero-alloc inline fast path: serve synchronously right on the cldflt.sys
                        // callback thread with 0 thread hops. Leave WorkerOwned=false so if a 2nd
                        // concurrent reader arrives mid-fetch, a dedicated worker starts immediately!
                        state.InlineActive = true;
                        state.LastPlannedEnd = aligned.End;
                        CancellationTokenSource inlineCts = state.RentCts();
                        inlineClaim = new InFlightClaim(aligned, inlineCts);
                        state.InFlight.Add(aligned);
                        state.InFlightClaims.Add(inlineClaim);
                        if (_timing is not null)
                        {
                            inlineT1 = state.PendingEnqueuedTicks;
                            state.PendingCallbackTicks = 0;
                            state.PendingEnqueuedTicks = 0;
                        }
                        IncrementActiveWork();
                    }
                    else if (!state.WorkerOwned)
                    {
                        state.WorkerOwned = true;
                        directDispatch = true;
                        IncrementActiveWork();
                    }
                }
                else if (!state.WorkerOwned && Interlocked.Increment(ref _activeDirectWorkers) <= _maxConcurrency)
                {
                    state.WorkerOwned = true;
                    directDispatch = true;
                    IncrementActiveWork();
                }
                else
                {
                    if (!state.WorkerOwned)
                    {
                        Interlocked.Decrement(ref _activeDirectWorkers);
                    }
                    shouldWake = true;
                    IncrementActiveWork();
                }
            }
        }
        finally
        {
            state.Sync.Exit();
        }

        if (inlineClaim is not null)
        {
            ServeSingleChunkInline(state, ctx, inlineClaim, t0, inlineT1);
            return;
        }

        if (directDispatch)
        {
            if (_useDedicatedWorkers)
            {
                _dedicatedQueue!.Enqueue(state);
                _dedicatedWake!.Set();
            }
            else
            {
                ThreadPool.UnsafeQueueUserWorkItem(
                    static pair => pair.Coordinator.RunDirectFileWorker(pair.State),
                    (Coordinator: this, State: state),
                    preferLocal: false);
            }
        }
        else if (shouldWake)
        {
            if (!_workChannel.Writer.TryWrite(ctx.TransferKey))
            {
                DecrementActiveWork();
            }
        }
    }

    private void ServeSingleChunkInline(
        FileHydrationState state,
        TransferContext ctx,
        InFlightClaim claim,
        long hopT0,
        long hopT1)
    {
        long hopT2 = _timing is not null ? Stopwatch.GetTimestamp() : 0;
        int claimLength = (int)claim.Range.Length;
        byte[] rentedBuffer = PinnedBufferPool.Rent(claimLength);
        long startTicks = Stopwatch.GetTimestamp();
        HttpTimingStamp? httpStamp = _timing is not null ? HttpTimingStamp.AcquireThreadLocal() : null;
        bool handedOff = false;

        try
        {
            int bytesRead;
            long hopT4;
            try
            {
                ValueTask<int> vt = _store.ReadRangeAsync(
                    ctx.Sha256Hex,
                    claim.Range.Start,
                    rentedBuffer.AsMemory(0, claimLength),
                    claim.Cts.Token);
                bytesRead = vt.IsCompleted ? vt.GetAwaiter().GetResult() : vt.AsTask().GetAwaiter().GetResult();
                hopT4 = Stopwatch.GetTimestamp();
            }
            catch (OperationCanceledException) when (claim.Cts.IsCancellationRequested && !_shutdownCts.IsCancellationRequested)
            {
                double elapsedMs = HopTimingTracker.TicksToMs(Stopwatch.GetTimestamp() - startTicks);
                _trace.Record(new HydrationEvent(
                    DateTimeOffset.UtcNow,
                    HydrationEventKind.CancelledSkip,
                    ctx.RelativePath,
                    ctx.TransferKey,
                    claim.Range,
                    ByteRange.Empty,
                    ctx.ProcessId,
                    elapsedMs,
                    CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED,
                    "aborted in-flight store read"));
                return;
            }
            catch (Exception ex) when (!_shutdownCts.IsCancellationRequested)
            {
                double elapsedMs = HopTimingTracker.TicksToMs(Stopwatch.GetTimestamp() - startTicks);
                FailStillDemanded(state, ctx, claim.Range, ClassifyStoreFailure(ex), ex, elapsedMs);
                return;
            }

            double readElapsedMs = HopTimingTracker.TicksToMs(hopT4 - startTicks);
            bool fullStillDemanded = false;
            List<ByteRange>? stillDemanded = null;

            lock (state.Sync)
            {
                if (state.LiveRequests.Count <= 1 && state.ActiveDemand.ContainsRange(claim.Range))
                {
                    state.ActiveDemand.Subtract(claim.Range);
                    state.ZeroKeyDemand.ClearRange(claim.Range);
                    fullStillDemanded = true;
                }
                else
                {
                    stillDemanded = state.ActiveDemand.Intersect(claim.Range);
                    for (int i = 0; i < stillDemanded.Count; i++)
                    {
                        ByteRange slice = stillDemanded[i];
                        state.ActiveDemand.Subtract(slice);
                        state.ZeroKeyDemand.ClearRange(slice);
                    }
                }
            }

            if (fullStillDemanded)
            {
                int localLength = (int)Math.Min(claim.Range.Length, Math.Max(0, bytesRead));
                if (localLength > 0)
                {
                    try
                    {
                        int hr;
                        lock (state.TransferSync)
                        {
                            hr = _executor.TransferData(ctx, claim.Range.Start, rentedBuffer.AsMemory(0, localLength));
                        }
                        NoteDelivered(state, hr, claim.Range.Start, localLength);
                        long hopT5 = _timing is not null ? Stopwatch.GetTimestamp() : 0;

                        _trace.Record(new HydrationEvent(
                            DateTimeOffset.UtcNow,
                            hr >= 0 ? HydrationEventKind.Transferred : HydrationEventKind.TransferFailed,
                            ctx.RelativePath,
                            ctx.TransferKey,
                            claim.Range,
                            new ByteRange(claim.Range.Start, claim.Range.Start + localLength),
                            ctx.ProcessId,
                            readElapsedMs,
                            hr >= 0 ? CloudStatus.STATUS_SUCCESS : hr,
                            IsRequestGone(hr) ? $"request {ctx.RequestKey} already gone" : null));

                        if (_timing is not null && hr >= 0)
                        {
                            long hopT6 = Stopwatch.GetTimestamp();
                            long t3 = httpStamp is not null && httpStamp.FirstByteTicks > hopT2 ? httpStamp.FirstByteTicks : hopT2;
                            double demandMs = hopT0 > 0 && hopT1 >= hopT0 ? HopTimingTracker.TicksToMs(hopT1 - hopT0) : 0;
                            double wakeMs = hopT1 > 0 && hopT2 >= hopT1 ? HopTimingTracker.TicksToMs(hopT2 - hopT1) : 0;
                            double ttfbMs = t3 > hopT2 ? HopTimingTracker.TicksToMs(t3 - hopT2) : 0;
                            double bodyMs = hopT4 >= t3 ? HopTimingTracker.TicksToMs(hopT4 - t3) : 0;
                            double cfExecMs = hopT5 >= hopT4 ? HopTimingTracker.TicksToMs(hopT5 - hopT4) : 0;
                            double traceMs = hopT6 >= hopT5 ? HopTimingTracker.TicksToMs(hopT6 - hopT5) : 0;
                            long startRef = hopT0 > 0 ? hopT0 : hopT2;
                            _timing.Record(new HopTimingSample(
                                demandMs, wakeMs, ttfbMs, bodyMs, cfExecMs, traceMs,
                                HopTimingTracker.TicksToMs(hopT6 - startRef), localLength));
                        }
                    }
                    catch (Exception ex)
                    {
                        FailSlice(state, ctx, claim.Range, claim.Range, CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL, ex.Message, readElapsedMs);
                    }
                }
            }
            else if (stillDemanded is { Count: > 0 })
            {
                for (int i = 0; i < stillDemanded.Count; i++)
                {
                    ByteRange slice = stillDemanded[i];
                    int localOffset = (int)(slice.Start - claim.Range.Start);
                    int localLength = (int)Math.Min(slice.Length, Math.Max(0, bytesRead - localOffset));
                    if (localLength <= 0) continue;
                    try
                    {
                        int hr;
                        lock (state.TransferSync)
                        {
                            hr = _executor.TransferData(ctx, slice.Start, rentedBuffer.AsMemory(localOffset, localLength));
                        }
                        NoteDelivered(state, hr, slice.Start, localLength);
                        _trace.Record(new HydrationEvent(
                            DateTimeOffset.UtcNow,
                            hr >= 0 ? HydrationEventKind.Transferred : HydrationEventKind.TransferFailed,
                            ctx.RelativePath,
                            ctx.TransferKey,
                            claim.Range,
                            new ByteRange(slice.Start, slice.Start + localLength),
                            ctx.ProcessId,
                            readElapsedMs,
                            hr >= 0 ? CloudStatus.STATUS_SUCCESS : hr,
                            null));
                    }
                    catch (Exception ex)
                    {
                        FailSlice(state, ctx, claim.Range, slice, CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL, ex.Message, readElapsedMs);
                    }
                }
            }
        }
        catch (Exception ex) when (!_shutdownCts.IsCancellationRequested)
        {
            RecordWorkerFault(state.TransferKey, ex);
        }
        finally
        {
            if (httpStamp is not null)
            {
                HttpTimingStamp.ReleaseThreadLocal();
            }
            PinnedBufferPool.Return(rentedBuffer);
            lock (state.Sync)
            {
                state.InlineActive = false;
                state.InFlight.Subtract(claim.Range);
                state.InFlightClaims.Remove(claim);
                PruneServedRequestsLocked(state);
                state.ReturnCts(claim.Cts);

                if (!state.WorkerOwned && !state.Retired && !state.ActiveDemand.FindFirstUncovered(state.InFlight).IsEmpty)
                {
                    state.WorkerOwned = true;
                    handedOff = true;
                }
            }

            if (handedOff)
            {
                _dedicatedQueue!.Enqueue(state);
                _dedicatedWake!.Set();
            }
            else
            {
                DecrementActiveWork();
            }
        }
    }

    private void DedicatedWorkerLoop()
    {
        CancellationToken token = _shutdownCts.Token;
        var spin = new SpinWait();
        while (!token.IsCancellationRequested)
        {
            if (_dedicatedQueue!.TryDequeue(out FileHydrationState? state))
            {
                spin.Reset();
                try
                {
                    ProcessFileWorkOwnedAsync(state, token).GetAwaiter().GetResult();
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    RecordWorkerFault(state.TransferKey, ex);
                }
                finally
                {
                    DecrementActiveWork();
                }
                continue;
            }

            // Brief spin (~150 µs) catches back-to-back cldflt.sys FETCH_DATA callbacks with ~2 µs wake-up,
            // then parks cleanly on AutoResetEvent with 0% CPU when idle.
            if (spin.Count < 80)
            {
                spin.SpinOnce();
            }
            else
            {
                _dedicatedWake!.WaitOne(50);
                spin.Reset();
            }
        }
    }

    private void RunDirectFileWorker(FileHydrationState state)
    {
        _ = RunDirectFileWorkerAsync(state);
    }

    private async Task RunDirectFileWorkerAsync(FileHydrationState state)
    {
        try
        {
            await ProcessFileWorkOwnedAsync(state, _shutdownCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!_shutdownCts.IsCancellationRequested)
        {
            RecordWorkerFault(state.TransferKey, ex);
        }
        finally
        {
            Interlocked.Decrement(ref _activeDirectWorkers);
            DecrementActiveWork();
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
                snapped = ByteRange.Empty;
            }
            else if (state.LatestContext is null)
            {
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

        lock (state.Sync)
        {
            if (state.WorkerOwned)
            {
                return;
            }
            state.WorkerOwned = true;
        }

        await ProcessFileWorkOwnedAsync(state, shutdownToken).ConfigureAwait(false);
    }

    private async Task ProcessFileWorkOwnedAsync(FileHydrationState state, CancellationToken shutdownToken)
    {
        bool released = false;
        var pipeline = new List<PipelinedChunk>(_pipelineDepth);
        var eligibleIndices = new List<int>(_pipelineDepth);
        var eligibleTasks = new List<Task<ChunkReadOutcome>>(_pipelineDepth);

        try
        {
            while (!shutdownToken.IsCancellationRequested)
            {
                // 1. Fill the per-file fetch pipeline (up to _pipelineDepth parallel reads).
                //    All chunks are still transferred strictly in FIFO ascending order below.
                while (pipeline.Count < _pipelineDepth && !shutdownToken.IsCancellationRequested)
                {
                    InFlightClaim? claim;
                    TransferContext? ctx;
                    long hopT0 = 0;
                    long hopT1 = 0;
                    long hopT2 = 0;

                    bool hasMoreUncovered = false;
                    lock (state.Sync)
                    {
                        ByteRange uncovered = state.ActiveDemand.FindFirstUncovered(state.InFlight);
                        if (state.Retired || uncovered.IsEmpty || state.LatestContext is null)
                        {
                            if (pipeline.Count == 0)
                            {
                                state.WorkerOwned = false;
                                released = true;
                                return;
                            }
                            break;
                        }

                        long targetChunkSize = ComputeAdaptiveChunkSizeLocked(state, uncovered);
                        long chunkLen = Math.Min(targetChunkSize, uncovered.Length);
                        var chunk = new ByteRange(uncovered.Start, uncovered.Start + chunkLen);
                        RangeMath.ValidateTransferRange(chunk.Start, chunk.Length, state.FileSize);

                        state.LastPlannedEnd = chunk.End;
                        CancellationTokenSource cts = state.RentCts();
                        claim = new InFlightClaim(chunk, cts);
                        state.InFlight.Add(chunk);
                        state.InFlightClaims.Add(claim);
                        ctx = state.LatestContext;
                        hasMoreUncovered = !state.ActiveDemand.FindFirstUncovered(state.InFlight).IsEmpty;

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
                    byte[] rentedBuffer = PinnedBufferPool.Rent(claimLength);
                    long startTicks = Stopwatch.GetTimestamp();
                    HttpTimingStamp? httpStamp = _timing is not null ? new HttpTimingStamp() : null;
                    bool offload = pipeline.Count > 0 || hasMoreUncovered;
                    Task<ChunkReadOutcome> readTask = offload
                        ? Task.Run(() => ExecuteStoreReadAsync(
                            ctx.Sha256Hex,
                            claim.Range.Start,
                            rentedBuffer,
                            claimLength,
                            claim.Cts.Token,
                            httpStamp))
                        : ExecuteStoreReadAsync(
                            ctx.Sha256Hex,
                            claim.Range.Start,
                            rentedBuffer,
                            claimLength,
                            claim.Cts.Token,
                            httpStamp);

                    pipeline.Add(new PipelinedChunk(
                        claim,
                        ctx,
                        rentedBuffer,
                        startTicks,
                        hopT0,
                        hopT1,
                        hopT2,
                        httpStamp,
                        readTask));
                }

                if (pipeline.Count == 0)
                {
                    lock (state.Sync)
                    {
                        state.WorkerOwned = false;
                        released = true;
                    }
                    return;
                }

                // 2. Pick any already-completed pipelined chunk whose contiguous predecessor is not
                //    still pending (preserves strict in-order delivery within a sequential run while
                //    eliminating head-of-line blocking across disjoint parallel stripes).
                int readyIdx = -1;
                for (int i = 0; i < pipeline.Count; i++)
                {
                    if (pipeline[i].ReadTask.IsCompleted && IsOrderEligible(pipeline, i))
                    {
                        readyIdx = i;
                        break;
                    }
                }
                if (readyIdx < 0)
                {
                    if (pipeline.Count == 1)
                    {
                        readyIdx = 0;
                    }
                    else
                    {
                        eligibleIndices.Clear();
                        eligibleTasks.Clear();
                        for (int i = 0; i < pipeline.Count; i++)
                        {
                            if (IsOrderEligible(pipeline, i))
                            {
                                eligibleIndices.Add(i);
                                eligibleTasks.Add(pipeline[i].ReadTask);
                            }
                        }
                        if (eligibleTasks.Count == 1)
                        {
                            readyIdx = eligibleIndices[0];
                        }
                        else
                        {
                            Task<ChunkReadOutcome> done = await Task.WhenAny(eligibleTasks).ConfigureAwait(false);
                            for (int k = 0; k < eligibleTasks.Count; k++)
                            {
                                if (ReferenceEquals(eligibleTasks[k], done))
                                {
                                    readyIdx = eligibleIndices[k];
                                    break;
                                }
                            }
                            if (readyIdx < 0) readyIdx = eligibleIndices[0];
                        }
                    }
                }

                static bool IsOrderEligible(List<PipelinedChunk> list, int idx)
                {
                    long start = list[idx].Claim.Range.Start;
                    for (int j = 0; j < idx; j++)
                    {
                        if (list[j].Claim.Range.End == start)
                        {
                            return false;
                        }
                    }
                    return true;
                }

                PipelinedChunk head = pipeline[readyIdx];
                pipeline.RemoveAt(readyIdx);
                try
                {
                    ChunkReadOutcome outcome = await head.ReadTask.ConfigureAwait(false);
                    double readElapsedMs = HopTimingTracker.TicksToMs(outcome.EndTicks - head.StartTicks);

                    if (outcome.Exception is not null)
                    {
                        if (outcome.Exception is OperationCanceledException &&
                            head.Claim.Cts.IsCancellationRequested &&
                            !shutdownToken.IsCancellationRequested)
                        {
                            _trace.Record(new HydrationEvent(
                                DateTimeOffset.UtcNow,
                                HydrationEventKind.CancelledSkip,
                                head.Context.RelativePath,
                                head.Context.TransferKey,
                                head.Claim.Range,
                                ByteRange.Empty,
                                head.Context.ProcessId,
                                readElapsedMs,
                                CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED,
                                "aborted in-flight store read"));
                            continue;
                        }

                        if (!shutdownToken.IsCancellationRequested)
                        {
                            FailStillDemanded(
                                state,
                                head.Context,
                                head.Claim.Range,
                                ClassifyStoreFailure(outcome.Exception),
                                outcome.Exception,
                                readElapsedMs);
                        }
                        continue;
                    }

                    // Fast path: common unkeyed single-reader full-chunk transfer with zero List/IntervalSet allocations!
                    bool fastPathDelivered = false;
                    bool fullStillDemanded = false;
                    List<ByteRange>? stillDemanded = null;
                    bool wasTrimmed = false;

                    lock (state.Sync)
                    {
                        if (state.LiveRequests.Count == 0 && state.ActiveDemand.ContainsRange(head.Claim.Range))
                        {
                            state.ActiveDemand.Subtract(head.Claim.Range);
                            state.ZeroKeyDemand.ClearRange(head.Claim.Range);
                            fullStillDemanded = true;
                        }
                        else
                        {
                            stillDemanded = state.ActiveDemand.Intersect(head.Claim.Range);
                            wasTrimmed = stillDemanded.Count > 1 ||
                                (stillDemanded.Count == 1 && stillDemanded[0] != head.Claim.Range);

                            for (int i = 0; i < stillDemanded.Count; i++)
                            {
                                ByteRange slice = stillDemanded[i];
                                state.ActiveDemand.Subtract(slice);
                                state.ZeroKeyDemand.ClearRange(slice);
                            }
                        }
                    }

                    if (fullStillDemanded)
                    {
                        int localLength = (int)Math.Min(head.Claim.Range.Length, Math.Max(0, outcome.BytesRead));
                        if (localLength > 0)
                        {
                            try
                            {
                                int hr;
                                lock (state.TransferSync)
                                {
                                    hr = _executor.TransferData(
                                        head.Context,
                                        head.Claim.Range.Start,
                                        head.Buffer.AsMemory(0, localLength));
                                }
                                NoteDelivered(state, hr, head.Claim.Range.Start, localLength);
                                long hopT5 = _timing is not null ? Stopwatch.GetTimestamp() : 0;

                                _trace.Record(new HydrationEvent(
                                    DateTimeOffset.UtcNow,
                                    hr >= 0 ? HydrationEventKind.Transferred : HydrationEventKind.TransferFailed,
                                    head.Context.RelativePath,
                                    head.Context.TransferKey,
                                    head.Claim.Range,
                                    new ByteRange(head.Claim.Range.Start, head.Claim.Range.Start + localLength),
                                    head.Context.ProcessId,
                                    readElapsedMs,
                                    hr >= 0 ? CloudStatus.STATUS_SUCCESS : hr,
                                    IsRequestGone(hr) ? $"request {head.Context.RequestKey} already gone" : null));

                                if (_timing is not null && hr >= 0)
                                {
                                    RecordHopSample(in head, outcome.EndTicks, hopT5, localLength);
                                }
                                fastPathDelivered = true;
                            }
                            catch (Exception ex)
                            {
                                FailSlice(
                                    state,
                                    head.Context,
                                    head.Claim.Range,
                                    head.Claim.Range,
                                    CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL,
                                    ex.Message,
                                    readElapsedMs);
                                fastPathDelivered = true;
                            }
                        }
                        else
                        {
                            fastPathDelivered = true;
                        }
                    }

                    if (fastPathDelivered)
                    {
                        continue;
                    }

                    if (stillDemanded is null || stillDemanded.Count == 0)
                    {
                        _trace.Record(new HydrationEvent(
                            DateTimeOffset.UtcNow,
                            HydrationEventKind.CancelledSkip,
                            head.Context.RelativePath,
                            head.Context.TransferKey,
                            head.Claim.Range,
                            ByteRange.Empty,
                            head.Context.ProcessId,
                            readElapsedMs,
                            CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED,
                            "cancelled before CfExecute"));
                        continue;
                    }

                    if (wasTrimmed)
                    {
                        _trace.Record(new HydrationEvent(
                            DateTimeOffset.UtcNow,
                            HydrationEventKind.PartialCancelTrim,
                            head.Context.RelativePath,
                            head.Context.TransferKey,
                            head.Claim.Range,
                            stillDemanded[0],
                            head.Context.ProcessId,
                            readElapsedMs,
                            CloudStatus.STATUS_SUCCESS,
                            $"remainingSlices={stillDemanded.Count}"));
                    }

                    for (int sIdx = 0; sIdx < stillDemanded.Count; sIdx++)
                    {
                        ByteRange slice = stillDemanded[sIdx];
                        List<(TransferContext Target, ByteRange Part)> targets;
                        lock (state.Sync)
                        {
                            targets = PlanDeliveryLocked(state, head.Context, slice);
                        }

                        try
                        {
                            for (int tIdx = 0; tIdx < targets.Count; tIdx++)
                            {
                                var (target, part) = targets[tIdx];
                                int localOffset = (int)(part.Start - head.Claim.Range.Start);
                                int localLength = (int)Math.Min(part.Length, Math.Max(0, outcome.BytesRead - localOffset));
                                if (localLength <= 0)
                                {
                                    continue;
                                }

                                int hr;
                                lock (state.TransferSync)
                                {
                                    hr = _executor.TransferData(target, part.Start, head.Buffer.AsMemory(localOffset, localLength));
                                }
                                NoteDelivered(state, hr, part.Start, localLength);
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
                                    head.Context.RelativePath,
                                    head.Context.TransferKey,
                                    head.Claim.Range,
                                    new ByteRange(part.Start, part.Start + localLength),
                                    target.ProcessId,
                                    readElapsedMs,
                                    hr >= 0 ? CloudStatus.STATUS_SUCCESS : hr,
                                    IsRequestGone(hr) ? $"request {target.RequestKey} already gone" : null));

                                if (_timing is not null && hr >= 0)
                                {
                                    RecordHopSample(in head, outcome.EndTicks, hopT5, localLength);
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            FailSlice(state, head.Context, head.Claim.Range, slice, CloudStatus.STATUS_CLOUD_FILE_UNSUCCESSFUL, ex.Message, readElapsedMs);
                        }
                    }
                }
                finally
                {
                    CompleteClaimCleanup(state, in head);
                }
            }
        }
        finally
        {
            while (pipeline.Count > 0)
            {
                int lastIdx = pipeline.Count - 1;
                PipelinedChunk orphan = pipeline[lastIdx];
                pipeline.RemoveAt(lastIdx);
                try { orphan.Claim.Cts.Cancel(); } catch (ObjectDisposedException) { }
                try { await orphan.ReadTask.ConfigureAwait(false); } catch { }
                CompleteClaimCleanup(state, in orphan);
            }

            if (!released)
            {
                lock (state.Sync)
                {
                    state.WorkerOwned = false;
                }
            }
        }
    }

    /// <summary>
    /// On GitHub's hosted runners each <c>CfExecute(TRANSFER_DATA)</c> costs 8 to 15 ms whatever its size,
    /// because the placeholder write pays the disk's per-write cost, so a sequential reader that cldflt.sys
    /// feeds in ~512 KB requests is capped near 50 MB/s. When a request continues on from the last range
    /// we planned, widen it so one HTTP read and one transfer cover up to the sequential chunk size
    /// (4 MiB by default). The widening stops at the end of the file and at the first byte that is already
    /// delivered, in flight or demanded, so random reads and re-reads are untouched and nothing is sent twice.
    /// Widening only starts once a reader has asked for 1 MiB in order, so short reads that Windows splits
    /// stay as asked. Runs are tracked apart from delivered ranges, which go stale when a file is dehydrated.
    /// </summary>
    private ByteRange ExtendSequentialReadAheadLocked(FileHydrationState state, ByteRange aligned)
    {
        if (state.SequentialPlanEnd <= 0 || aligned.Start != state.SequentialPlanEnd)
        {
            // Windows' own read-ahead can ask again for part of the window already planned for
            // this run; that is not a new run, so leave the run as it is.
            if (state.SequentialPlanEnd > 0 &&
                aligned.Start >= state.SequentialRunStart &&
                aligned.End <= state.SequentialPlanEnd)
            {
                return aligned;
            }
            StartRun(state, aligned);
            return aligned;
        }

        // Windows can split one small read into back-to-back requests, so only widen once the
        // reader itself has asked for at least 1 MiB in order. Random 64 KB reads never get there.
        long runBefore = state.SequentialRunBytes;
        state.SequentialRunBytes = runBefore + aligned.Length;
        state.SequentialPlanEnd = aligned.End;
        if (runBefore < SequentialReadAheadMinRun || aligned.End >= state.FileSize)
        {
            return aligned;
        }

        long targetEnd = Math.Min(state.FileSize, aligned.Start + _maxSequentialChunkSize);
        if (targetEnd <= aligned.End)
        {
            return aligned;
        }

        var extension = new ByteRange(aligned.End, targetEnd);
        long stop = targetEnd;
        stop = FirstOverlapStart(state.Delivered, extension, stop);
        stop = FirstOverlapStart(state.InFlight, extension, stop);
        stop = FirstOverlapStart(state.ActiveDemand, extension, stop);

        // Transfers must end on a page boundary unless they end at EOF.
        if (stop < state.FileSize)
        {
            stop -= stop % RangeMath.PageSize;
        }
        if (stop <= aligned.End)
        {
            // Something is already there right after this request (for example an earlier random
            // read). Windows will ask for what follows it, so start counting again from there.
            StartRun(state, aligned);
            return aligned;
        }

        state.SequentialPlanEnd = stop;
        return new ByteRange(aligned.Start, stop);

        static void StartRun(FileHydrationState state, ByteRange aligned)
        {
            state.SequentialRunStart = aligned.Start;
            state.SequentialRunBytes = aligned.Length;
            state.SequentialPlanEnd = aligned.End;
        }

        static long FirstOverlapStart(IntervalSet set, ByteRange range, long current)
        {
            if (!set.Overlaps(range))
            {
                return current;
            }
            List<ByteRange> hits = set.Intersect(range);
            return hits.Count > 0 ? Math.Min(current, hits[0].Start) : current;
        }
    }

    private static void NoteDelivered(FileHydrationState state, int hr, long offset, int length)
    {
        if (hr < 0 || length <= 0)
        {
            return;
        }
        lock (state.Sync)
        {
            state.Delivered.Add(ByteRange.FromOffsetLength(offset, length));
        }
    }

    private long ComputeAdaptiveChunkSizeLocked(FileHydrationState state, ByteRange uncovered)
    {
        if (_wholeFileBaseline)
        {
            return 1_048_576L;
        }

        if (_maxSequentialChunkSize <= _maxChunkSize)
        {
            return _maxChunkSize;
        }

        // Serve whatever cldflt.sys already requested in RequiredLength (up to 4 MiB) in one
        // HTTP request + one CfExecute call, without over-fetching unread bytes on random 64 KB reads.
        return Math.Clamp(uncovered.Length, _maxChunkSize, _maxSequentialChunkSize);
    }

    private Task<ChunkReadOutcome> ExecuteStoreReadAsync(
        string sha256Hex,
        long offset,
        byte[] buffer,
        int length,
        CancellationToken ct,
        HttpTimingStamp? httpStamp)
    {
        if (httpStamp is not null)
        {
            HttpTimingStamp.Current = httpStamp;
        }
        try
        {
            ValueTask<int> vt = _store.ReadRangeAsync(sha256Hex, offset, buffer.AsMemory(0, length), ct);
            if (vt.IsCompleted)
            {
                try
                {
                    int bytesRead = vt.GetAwaiter().GetResult();
                    return Task.FromResult(new ChunkReadOutcome(bytesRead, Stopwatch.GetTimestamp(), null));
                }
                catch (Exception ex)
                {
                    return Task.FromResult(new ChunkReadOutcome(0, Stopwatch.GetTimestamp(), ex));
                }
                finally
                {
                    if (httpStamp is not null)
                    {
                        HttpTimingStamp.Current = null;
                    }
                }
            }

            return AwaitStoreReadAsync(vt, httpStamp);
        }
        catch (Exception ex)
        {
            if (httpStamp is not null)
            {
                HttpTimingStamp.Current = null;
            }
            return Task.FromResult(new ChunkReadOutcome(0, Stopwatch.GetTimestamp(), ex));
        }
    }

    private static async Task<ChunkReadOutcome> AwaitStoreReadAsync(ValueTask<int> vt, HttpTimingStamp? httpStamp)
    {
        try
        {
            int bytesRead = await vt.ConfigureAwait(false);
            return new ChunkReadOutcome(bytesRead, Stopwatch.GetTimestamp(), null);
        }
        catch (Exception ex)
        {
            return new ChunkReadOutcome(0, Stopwatch.GetTimestamp(), ex);
        }
        finally
        {
            if (httpStamp is not null)
            {
                HttpTimingStamp.Current = null;
            }
        }
    }

    private void RecordHopSample(in PipelinedChunk head, long hopT4, long hopT5, int localLength)
    {
        long hopT6 = Stopwatch.GetTimestamp();
        long t3 = head.HttpStamp is not null && head.HttpStamp.FirstByteTicks > head.HopT2
            ? head.HttpStamp.FirstByteTicks
            : head.HopT2;
        double demandMs = head.HopT0 > 0 && head.HopT1 >= head.HopT0 ? HopTimingTracker.TicksToMs(head.HopT1 - head.HopT0) : 0;
        double wakeMs = head.HopT1 > 0 && head.HopT2 >= head.HopT1 ? HopTimingTracker.TicksToMs(head.HopT2 - head.HopT1) : 0;
        double ttfbMs = t3 > head.HopT2 ? HopTimingTracker.TicksToMs(t3 - head.HopT2) : 0;
        double bodyMs = hopT4 >= t3 ? HopTimingTracker.TicksToMs(hopT4 - t3) : 0;
        double cfExecMs = hopT5 >= hopT4 ? HopTimingTracker.TicksToMs(hopT5 - hopT4) : 0;
        double traceMs = hopT6 >= hopT5 ? HopTimingTracker.TicksToMs(hopT6 - hopT5) : 0;
        long startRef = head.HopT0 > 0 ? head.HopT0 : head.HopT2;
        double totalMs = HopTimingTracker.TicksToMs(hopT6 - startRef);

        _timing!.Record(new HopTimingSample(
            demandMs,
            wakeMs,
            ttfbMs,
            bodyMs,
            cfExecMs,
            traceMs,
            totalMs,
            localLength));
    }

    private static void CompleteClaimCleanup(FileHydrationState state, in PipelinedChunk chunk)
    {
        PinnedBufferPool.Return(chunk.Buffer);
        lock (state.Sync)
        {
            state.InFlight.Subtract(chunk.Claim.Range);
            state.InFlightClaims.Remove(chunk.Claim);
            PruneServedRequestsLocked(state);
            state.ReturnCts(chunk.Claim.Cts);
        }
    }

    private const int HrRequestCanceled = unchecked((int)0x8007018E);
    private const int HrRequestAborted = unchecked((int)0x8007018B);

    private static bool IsRequestGone(int hr) =>
        hr == HrRequestCanceled || hr == HrRequestAborted ||
        hr == CloudStatus.STATUS_CLOUD_FILE_REQUEST_CANCELED || hr == CloudStatus.STATUS_CLOUD_FILE_REQUEST_ABORTED;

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

        abandoned.Add(snapped);
        if (state.LiveRequests.TryGetValue(requestKey, out LiveRequest? cancelled) && snapped.Contains(cancelled.Requested))
        {
            state.LiveRequests.Remove(requestKey);
            abandoned.Add(cancelled.Range); // drop the read-ahead with the request it rode on
        }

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
        }
    }

    public async ValueTask DisposeAsync()
    {
        _workChannel.Writer.TryComplete();
        await _shutdownCts.CancelAsync().ConfigureAwait(false);
        foreach (FileHydrationState state in _files.Values)
        {
            List<CancellationTokenSource>? toCancel = null;
            lock (state.Sync)
            {
                if (state.InFlightClaims.Count > 0)
                {
                    toCancel = state.InFlightClaims.ConvertAll(c => c.Cts);
                }
            }
            CancelAll(toCancel);
        }
        if (_dedicatedThreads is not null)
        {
            for (int i = 0; i < _dedicatedThreads.Length; i++)
            {
                _dedicatedWake?.Set();
            }
            for (int i = 0; i < _dedicatedThreads.Length; i++)
            {
                _dedicatedThreads[i].Join(1000);
            }
            _dedicatedWake?.Dispose();
        }
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        foreach (FileHydrationState state in _files.Values)
        {
            state.DisposePooledCts();
        }
        _shutdownCts.Dispose();
    }

    private static TaskCompletionSource CreateCompletedTcs()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }

    private readonly record struct ChunkReadOutcome(int BytesRead, long EndTicks, Exception? Exception);

    private readonly record struct PipelinedChunk(
        InFlightClaim Claim,
        TransferContext Context,
        byte[] Buffer,
        long StartTicks,
        long HopT0,
        long HopT1,
        long HopT2,
        HttpTimingStamp? HttpStamp,
        Task<ChunkReadOutcome> ReadTask);

    private sealed record InFlightClaim(ByteRange Range, CancellationTokenSource Cts);

    // Range is what Hydrant will transfer for the request (it can include sequential read-ahead);
    // Requested is what Windows asked for, which is what a CANCEL_FETCH_DATA for it covers.
    private sealed record LiveRequest(TransferContext Context, ByteRange Range, ByteRange Requested);

    private sealed class FileHydrationState(long transferKey, TransferContext? initialContext)
    {
        private readonly Stack<CancellationTokenSource> _ctsPool = new(8);

        public long TransferKey { get; } = transferKey;
        public Lock Sync { get; } = new();
        public Lock TransferSync { get; } = new();
        public TransferContext? LatestContext { get; set; } = initialContext;
        public long FileSize { get; set; } = initialContext?.FileSize ?? 0;
        public IntervalSet ActiveDemand { get; } = new();
        public DemandCounter ZeroKeyDemand { get; } = new();
        public IntervalSet InFlight { get; } = new();
        public IntervalSet Delivered { get; } = new();
        public List<InFlightClaim> InFlightClaims { get; } = [];
        public HashSet<long> PreCancelledRequestKeys { get; } = [];
        public Dictionary<long, LiveRequest> LiveRequests { get; } = [];

        public bool WorkerOwned { get; set; }
        public bool InlineActive { get; set; }
        public bool Retired { get; set; }
        public long LastPlannedEnd { get; set; } = -1;
        public int SequentialRunCount { get; set; }
        public long SequentialRunBytes { get; set; }
        public long SequentialRunStart { get; set; } = -1;
        public long SequentialPlanEnd { get; set; } = -1;
        public long PendingCallbackTicks { get; set; }
        public long PendingEnqueuedTicks { get; set; }

        public CancellationTokenSource RentCts()
            => _ctsPool.Count > 0 ? _ctsPool.Pop() : new CancellationTokenSource();

        public void ReturnCts(CancellationTokenSource cts)
        {
            if (_ctsPool.Count < 8 && cts.TryReset())
            {
                _ctsPool.Push(cts);
            }
            else
            {
                cts.Dispose();
            }
        }

        public void DisposePooledCts()
        {
            lock (Sync)
            {
                while (_ctsPool.Count > 0)
                {
                    _ctsPool.Pop().Dispose();
                }
            }
        }
    }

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

                if (delta > 0 && cursor < seg.Start)
                {
                    AppendMerged(next, new Segment(cursor, seg.Start, delta));
                }

                if (seg.Start < range.Start)
                {
                    AppendMerged(next, new Segment(seg.Start, range.Start, seg.Count));
                }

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
