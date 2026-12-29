# Performance plan

How Hydrant gets from where it is today to reading remote files considerably faster than `rclone mount`, layer by layer, in .NET 11 and nothing else.

The [roadmap](../ROADMAP.md#up-next-speed) has the short version. This page has the detail: what each read costs today, which layer each piece of work changes, what number it has to hit, and how the [benchmark](../BENCHMARKS.md) proves it.

## Ground rules

1. **.NET 11 only.** Every line of Hydrant stays C# on .NET 11, compiled with NativeAOT. Low-level work happens inside .NET: `unsafe` code, `Span<T>`, pinned and pooled memory, hardware intrinsics, and P/Invoke to Windows APIs. There is no C, C++ or Rust hot path.
2. **When .NET 11 is the limit, fix .NET.** If a profile shows the runtime or a library in .NET is what's slow, the plan is a fix in [dotnet/runtime](https://github.com/dotnet/runtime), with a stopgap in this repository until the fix ships. [Where .NET itself may be the limit](#where-net-itself-may-be-the-limit) explains how.
3. **Measure before and after.** No change counts as faster until the benchmark shows it on the CI runner and on a Windows 11 PC. Every number on this page marked *measured* came from a benchmark run. Every other number is a target.
4. **Correctness doesn't move.** The 64-reader torture run, the exact-range check and the byte-for-byte hash in the benchmark must still pass after every change.

## Where things stand

Measured on GitHub's Windows Server runner on December 28, 2026, reading one 2 GB file from a local HTTP server. rclone's column is its best result across the two runs in [BENCHMARKS.md](../BENCHMARKS.md), and Hydrant's is from the first run:

| Measure | rclone's best | Hydrant | Gap |
|---|---:|---:|---:|
| First 64 KB | 3.9 ms | 12.5 ms | 3.2x slower |
| Random reads, cold | 33.6 MB/s | 1.5 MB/s | 22x slower |
| Random reads, warm | 222.8 MB/s | 4.0 MB/s | 56x slower |
| Sequential | 1,544.8 MB/s | 5.7 MB/s | 271x slower |

A 64 KB random read costs Hydrant about 42 ms on average (200 reads in 8.6 s). rclone, reading from the same server through the same kernel, takes about 1.9 ms. Since the server and the network are shared, most of the difference has to be inside Hydrant or in how it uses Windows and .NET.

## What one read goes through

This is the path of a single cold 64 KB read today, with the code that handles each step.

| Step | What happens | Where |
|---|---|---|
| 1 | A program calls `ReadFile` on a placeholder. `cldflt.sys` finds the range isn't on disk and sends `FETCH_DATA` to Hydrant's process | Windows |
| 2 | The callback arrives on a Windows thread and enters .NET through an `[UnmanagedCallersOnly]` function | `src/Hydrant.Interop/CfCallbackBridge.cs` |
| 3 | The coordinator records the demand, writes a trace event, and posts the file's key to a `Channel<long>` | `src/Hydrant.Core/HydrationCoordinator.cs` |
| 4 | A thread-pool worker wakes, takes ownership of the file and plans one chunk of at most 64 KB | `HydrationCoordinator.ProcessFileWorkAsync` |
| 5 | `HttpClient` sends a `Range` request through `SocketsHttpHandler` and reads the body into a buffer rented from `ArrayPool` | `src/Hydrant.Core/HttpRangeBlobStore.cs` |
| 6 | The worker re-checks demand, then calls `CfExecute(TRANSFER_DATA)` with the buffer pinned by `fixed` | `src/Hydrant.Cli/Win32CfExecutor.cs` |
| 7 | `cldflt.sys` writes the data into the file and completes the program's `ReadFile` | Windows |
| 8 | The worker writes another trace event and loops for any remaining demand | `HydrationCoordinator` |

Reading the code suggests four places to look first. These are leads, not findings, until step-level timing confirms them:

- **Console tracing on the hot path.** Every event is formatted as a string and written with `Console.WriteLine`, which takes a lock and writes synchronously. A read records at least two events.
- **An unbounded event history.** `HydrationTraceLog` keeps every event in a `ConcurrentQueue` for the life of the mount, so memory grows with every read.
- **One chunk at a time per file.** Each file has one worker that moves one 64 KB chunk, waits for the network, transfers it, then plans the next. This fixed a real bug (pages of zeros when several workers wrote one file) but it serialises everything, and a 1 MB sequential read becomes sixteen round trips in a row.
- **Thread hops.** A read crosses from the Windows callback thread to the channel, to a thread-pool worker, to socket completions and back. Each hop can cost a context switch and a wait for the thread pool.

## Step 0, first results

Measured on GitHub's Windows Server runner on December 29, 2026, on a build from before the timing and quiet console work landed in main. Times are the mean per event during the random cold phase (200 reads of 64 KB), with console output of every event on, and off:

| Step | Console output on | Console output off |
|---|---:|---:|
| FETCH_DATA callback, before it returns to Windows | 11.2 ms | 0.03 ms |
| Recording one trace event | 8.8 ms | 0.002 ms |
| Waiting for the file's worker | 18.7 ms | 13.1 ms |
| HTTP request to headers | 1.4 ms | 0.7 ms |
| HTTP body, 64 KB | 0.2 ms | 0.2 ms |
| `CfExecute` transfer, 64 KB | 16.7 ms | 14.1 ms |
| One chunk, start to finish | 24.7 ms | 15.0 ms |

What this shows:

- **The network isn't the problem.** Fetching 64 KB over HTTP takes about 1 ms.
- **The `CfExecute` transfer is.** Handing 64 KB to Windows takes 13 to 17 ms per call, in every phase and in both modes. That one call is most of each chunk.
- **Console output was the second cost.** Writing every event to the console took 5 to 12 ms per event, inside the callback Windows waits on. With it off, the first 64 KB read fell from 18.9 ms to 1.9 ms. Main now keeps it off unless you pass `--verbose`.
- **Reads queue behind each other.** Because each file has one worker moving one chunk at a time, a new read waits about 13 ms for the transfer ahead of it to finish.
- **Warm reads still reach Hydrant.** The second pass over the same 200 offsets caused 68 to 107 new fetches, so some ranges Windows was given weren't kept.
- **Sequential reads move 64 KB at a time.** Reading 256 MB took about 4,200 chunks of 64 KB, each paying the transfer cost.

So the order of the work changes: first find out why one `CfExecute` transfer costs 13 ms (whether it grows with the chunk size, and what `cldflt.sys` and NTFS are doing during it, using the Windows Performance Recorder profile), then the console output, then parallel chunks and larger transfers.

## Why one transfer costs so much on the runner

A second experiment on December 29, 2026 ([Transfer experiment](../.github/workflows/transfer-experiment.yml)) answered the question from step 0:

- **The runner's disk is slow for small random writes.** A plain 64 KB write at a random offset in an ordinary file on the same drive took 20 to 21 ms, before any Cloud Files code was involved. `CfExecute` has to write the data into the placeholder, so it pays the same cost. The 6 to 17 ms per transfer measured earlier is mostly this disk.
- **Defender isn't the cause.** Real-time protection is off on the runner, and excluding the folder changed nothing beyond run-to-run noise.
- **The cost is per call, not per byte.** A 1 MB or 4 MB transfer took about as long as a 64 KB one (6 to 15 ms). With 1 MB chunks (`--chunk-kb 1024`), sequential reads went from 7 MB/s to 89 to 93 MB/s, and the first 64 KB from about 10 ms to 1.3 ms.
- **Warm reads still go back to Hydrant.** Between 108 and 180 chunks were fetched again on the second pass in every variant.

What this means:

- On a desktop with an NVMe drive, a small write costs far less, so the runner overstates Hydrant's cost. The Windows 11 results will show by how much.
- rclone with its cache writes to disk in the background, and rclone with no cache doesn't write at all. Hydrant has to write before Windows lets the read finish, because that's how the Cloud Files API works. So the plan has to keep the number of transfers low: bigger chunks for sequential reads, combining nearby ranges, and fixing the warm reads that fetch again.

## The latency budget

The goal for a cold 64 KB read from a local server is **under 2 ms end to end**, about twice as fast as rclone's measured 3.9 ms for the first read. This is how that time is meant to split. Step 0 of the plan replaces the targets with measured numbers.

| Step | Target |
|---|---:|
| Windows to Hydrant's callback (steps 1 and 2) | 0.15 ms |
| Recording demand and handing off (step 3) | 0.02 ms |
| Worker wake-up (step 4) | 0.05 ms |
| HTTP request to first byte on localhost (step 5) | 0.4 ms |
| Reading 64 KB of body (step 5) | 0.2 ms |
| `CfExecute` transfer and completion (steps 6 and 7) | 0.5 ms |
| Slack | 0.68 ms |
| **Total** | **under 2 ms** |

Allocations per read have a budget too: **zero bytes** in steady state, checked with the .NET allocation counters.

## The plan, in order of expected impact

Each step lists the layer it changes, the target, and the benchmark evidence that proves it. A step is done when both the CI runner and a Windows 11 run meet its target and BENCHMARKS.md is updated.

### Step 0: Measure every hop

Nothing else starts until this is in, because the order of the later steps depends on it.

- Stamp each step in the table above with `Stopwatch.GetTimestamp()` and carry the stamps with the request. Print a per-step breakdown (median, 99th percentile) with a new `--trace-timing` flag, and emit the same values as `EventSource` events so they show up in ETW traces.
- Add `scripts/perf/hydrant.wprp`, a Windows Performance Recorder profile that captures `cldflt.sys` activity, CPU sampling, context switches, TCP events and the .NET runtime's thread pool, GC and networking events in one trace.
- Extend `compare.ps1` to collect the breakdown and to report allocations per read and CPU time per MB.

**Proves it:** BENCHMARKS.md gets a measured latency budget beside the target one, and each later step names the row it moves.

### Step 1: Take work off the hot path

Layer: Hydrant's own C#.

- Move trace formatting and console output off the read path: events go into a fixed-size ring buffer of structs, and a background writer formats them. Console output of every event becomes opt-in (`--verbose`).
- Replace the unbounded event history with a bounded ring.
- Stop allocating per chunk: reuse `CancellationTokenSource` objects, intern relative paths, keep per-file state in arrays instead of lists, and remove LINQ and closures from the read path.
- Shorten the hand-off: let the callback start the worker for its file directly when the file has no owner, so a read doesn't wait on a general queue.

**Target:** first 64 KB under 4 ms and random cold at least 34 MB/s, which is rclone's level. Zero allocations per read.

### Step 2: Keep the pipe full

Layer: the coordinator.

- **Several chunks in flight per file.** Fetch chunks in parallel but hand them to `CfExecute` in file order from a single transfer loop. This keeps the guarantee that fixed the zero-page bug (one writer per file, in order) while the network work overlaps.
- **Adaptive chunk size.** Keep 64 KB for random access. When a file is read in order, grow each chunk toward 4 MB, in 4 KB multiples, and shrink it again on a seek.
- **Read-ahead by default.** Turn on the existing adaptive prefetcher for sequential readers without a flag, with a budget so it can't flood the disk.
- **Parallel range requests.** Split each large chunk into several concurrent HTTP ranges on separate connections, so one slow response doesn't stall the rest.

**Target:** sequential at least 1,545 MB/s (rclone's best), then 3,100 MB/s. Random cold at least 70 MB/s.

### Step 3: Make warm reads free

Layer: how Hydrant marks data with Windows.

- Find out why warm reads are slow. Once a range is transferred, Windows should serve later reads from disk without asking Hydrant. Use `CfGetPlaceholderRangeInfo` in the benchmark to check which ranges Windows considers present after the cold pass, and the step timings to see whether warm reads reach Hydrant at all.
- If ranges are being transferred but not kept, fix how they're acknowledged. If the `PARTIAL` policy itself sends warm reads to the provider, compare it with `PROGRESSIVE` and the hydration policy modifiers, and document the trade-offs in the Field Guide.
- Turn on the local block cache by default, so a remount or a dehydrate doesn't fetch the same bytes again. Add a "warm after remount" step to the benchmark.

**Target:** random warm at least 450 MB/s, twice rclone's best full-cache result. Warm after remount at local disk speed.

### Step 4: Go lower, inside .NET 11

Layer: the HTTP stack, sockets, memory and code generation. Each item here is a measured A/B experiment behind a flag. It replaces the default only if the benchmark shows it's faster.

**HTTP.**

- Tune `SocketsHttpHandler` first: a `ConnectCallback` that sets `NoDelay` and buffer sizes, a warm connection pool opened at mount time, HTTP/2 with `EnableMultipleHttp2Connections` where the server supports it, and HTTP/3 over the MsQuic that ships with Windows 11.
- Build a minimal HTTP/1.1 range client directly on `System.Net.Sockets.Socket`: one request format, header parsing with `Span<byte>` and vectorised `IndexOf`, the body read straight into the transfer buffer, no per-request objects. Compare it with `HttpClient` on the same benchmark.
- Try WinHTTP through P/Invoke as a third option, since Windows' own HTTP stack has its own connection handling and may cost less per request.

**Sockets and completion.**

- .NET sockets already complete through I/O completion ports. If step 0 shows completion latency or context switches as a large share, bind the range client to a small set of dedicated threads that own their sockets, and try Windows Registered I/O (RIO) through P/Invoke, with receive buffers registered once at mount time.

**Memory.**

- Allocate transfer buffers once, 4 KB aligned, with `NativeMemory.AlignedAlloc` or on the pinned object heap (`GC.AllocateArray(pinned: true)`). Receive the HTTP body into the same memory that goes to `CfExecute`, so a read needs no copy and no `fixed`.
- Batch adjacent ranges into one `CfExecute` call where Windows allows it, up to the adaptive chunk size.

**Threads.**

- Replace thread-pool hops on the read path with a small set of dedicated threads and a custom scheduler, if step 0 shows thread-pool wake-ups in the budget.

**Code generation.**

- Build with `<OptimizationPreference>Speed</OptimizationPreference>`, target a modern instruction set where the release allows it (for example `x86-x64-v3`, with a baseline build kept for older machines), and feed NativeAOT static profile data (MIBC files) collected from the benchmark.
- Use `Vector128`/`Vector256` for the few loops that touch every byte: Merkle hashing setup, header parsing, and zero-page checks.
- Try Server GC and `GCConserveMemory` settings, with the allocation budget making GC rare in the first place.

**Target:** first 64 KB under 2 ms, the full latency budget met. Random cold at least 70 MB/s on localhost and still ahead of rclone in the high-latency benchmark mode.

### Step 5: Choices at the Windows level

Layer: how Hydrant uses Windows. Every option here has a cost, so each is written up in the Field Guide with its trade-offs before it ships.

- **Hydration policy.** `PARTIAL`, `PROGRESSIVE` and `FULL` behave differently for warm reads, for unaligned reads (the error 327 limit) and for how much `cldflt.sys` asks for at once. The benchmark runs each one and the default follows the measurements.
- **Proactive hydration.** `CfHydratePlaceholder` lets Hydrant ask Windows to pull data in ahead of a reader, which may cost less per byte than answering `FETCH_DATA` one range at a time.
- **ProjFS (Windows Projected File System).** It's built into Windows and callable from .NET through P/Invoke, so it fits the rules. But it fills a whole file on first read, which loses the main point of Hydrant for big files, and it has no cloud states in Explorer. It stays an experiment for small-file trees only.
- **A custom filesystem driver.** A kernel minifilter or a WinFsp-style driver would give full control, but it would mean kernel code in C, driver signing and an installer, which breaks the .NET-only rule and the "single exe, no installer" promise. It's out of scope.

**Target:** whichever policy and hydration mode the benchmark shows fastest becomes the default, with no loss on the torture run.

## Where .NET itself may be the limit

If a profile shows that time is going inside .NET rather than in Hydrant's code, the work moves upstream. For each runtime component below: the evidence that would show it's the limit, the kind of fix to propose, and the stopgap Hydrant uses until the fix ships.

| Component | Evidence that it's the limit | Proposed fix upstream | Stopgap in Hydrant |
|---|---|---|---|
| `SocketsHttpHandler` (System.Net.Http) | A BenchmarkDotNet comparison of `HttpClient` against the raw socket client from step 4, on the same localhost range requests, plus CPU samples in ETW that sit in connection pooling, header handling or the response stream | A PR to `area-System.Net.Http` with the benchmark attached, for the specific cost found: for example allocations per request, lock contention in the connection pool, or extra copies in the content stream | The raw socket range client, behind `--http-client raw` |
| `Socket` and I/O completion (System.Net.Sockets) | ETW traces showing time between a completion port wake-up and the continuation running, or more than one context switch per receive | A PR or issue in `area-System.Net.Sockets`, for example a way to complete receives inline on the I/O thread | Dedicated socket threads, or Registered I/O through P/Invoke |
| Thread pool (System.Threading) | The runtime's thread-pool events showing queue time or worker wake-up delays of more than 50 µs on an idle machine | An issue in `area-System.Threading` with the trace and a repro | A custom scheduler on dedicated threads for the read path |
| NativeAOT code generation | The same hot method running measurably slower under NativeAOT than under the JIT with dynamic PGO, shown by BenchmarkDotNet and the generated assembly | An issue in `area-NativeAOT-coreclr` or `area-CodeGen-coreclr` with a small repro and the assembly diff | Static PGO data, hand-written intrinsics, or restructured code for that method |
| Interop (P/Invoke and callbacks) | Time between `cldflt.sys` calling the callback and the first line of managed code, measured with ETW against a minimal callback | An issue in `area-Interop-coreclr` | Keep the callback body minimal and blittable |

How this is tracked:

- A new `docs/perf/upstream.md` will list each upstream issue or PR with its link, the benchmark numbers that support it, the Hydrant flag for the stopgap, and its status.
- Fixes in dotnet/runtime usually ship in the next major version. .NET 11 servicing releases take only small, low-risk changes. So a stopgap can stay for a full release cycle, and the table records which .NET version each fix is expected in.
- When a fix ships in a .NET 11 servicing release, the stopgap's flag is switched off by default and the benchmark runs both ways. The stopgap is removed once the runtime path is at least as fast.

## How the benchmark grows to prove it

- **Per-hop timing** (step 0) in every run.
- **A high-latency mode:** a small local proxy in the script adds a fixed delay, for example 20 ms, so the results reflect a real network, where round trips cost more than CPU.
- **A multi-reader mode:** several programs reading the same file at once, the case the torture test covers for correctness.
- **Warm after remount** (step 3).
- **Allocations and CPU per MB** for Hydrant, from the .NET runtime counters.
- **A regression gate:** CI fails a pull request that makes any Hydrant number more than 20% worse than main.

## Targets by step

All numbers are for the localhost benchmark, against rclone's best measured result on the same machine.

| After step | First 64 KB | Random cold | Random warm | Sequential |
|---|---:|---:|---:|---:|
| Today (measured) | 12.5 ms | 1.5 MB/s | 4.0 MB/s | 5.7 MB/s |
| rclone's best (measured) | 3.9 ms | 33.6 MB/s | 222.8 MB/s | 1,544.8 MB/s |
| 1: off the hot path | under 4 ms | 34 MB/s | | |
| 2: keep the pipe full | | 70 MB/s | | 1,545 MB/s, then 3,100 MB/s |
| 3: warm reads | | | 450 MB/s | |
| 4: lower level in .NET 11 | under 2 ms | 70 MB/s with latency on | | |

The goal for the plan as a whole is every column at about twice rclone's best, measured on both the CI runner and a Windows 11 PC.
