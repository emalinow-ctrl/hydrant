# Debugging Hydrant: Silent Worker Death, Stale Kernel Pointers, and Real `cldflt.sys` Quirks

When you build a Windows Cloud Files API (`cfapi.h` / `cldflt.sys`) sync provider in NativeAOT C#, unit tests and mocks only take you so far. Every single one of the hardest bugs in [Hydrant](https://github.com/emalinow-ctrl/hydrant) — a `.NET 11` NativeAOT provider that hydrates exact 4 KB-aligned byte ranges under concurrent reads and racing sub-range cancels — showed up when we asked *"how does each step fail?"* and then put the compiled binary in front of the real Windows minifilter in CI.

Here are the four bugs that broke hydration, how we proved each one with a failing test or live trace, and what we changed so they stay fixed.

---

## 1. Silent Worker Death: How One `IOException` Hung Every Reader Forever

Hydrant's `HydrationCoordinator` dispatches `FETCH_DATA` work across a bounded pool of background workers (`Task.Run(() => WorkerLoopAsync(...))`).

Originally, the worker loop caught `CloudStoreException` (the custom exception our fault-injecting store throws to simulate `STATUS_CLOUD_FILE_*` errors) and `OperationCanceledException` (when `CANCEL_FETCH_DATA` aborts an in-flight read). It did **not** catch ordinary exceptions like `IOException`, a store-side timeout, or a throwing `CfExecute` wrapper.

The failure mode was subtle and brutal:
1. A disk read threw `IOException`.
2. The exception escaped `WorkerLoopAsync`, terminating that background worker `Task` silently (unobserved until `DisposeAsync`).
3. `cldflt.sys` never received a `TRANSFER_DATA` completion for that range, so the calling process hung until the kernel's 60-second `ERROR_CLOUD_FILE_REQUEST_TIMEOUT`.
4. With $N$ workers, $N$ ordinary disk errors left the coordinator with **zero live workers** — healthy reads on unrelated files hung forever.

### Proving it first

Before touching production code, we added four regression tests in `WorkerFaultToleranceTests` designed to fail on `main`:
- Two bad reads with `maxConcurrency: 2`, followed by a healthy read on a third file.
- A store-side timeout (`OperationCanceledException` not caused by `CANCEL_FETCH_DATA`) — which previously spun in a tight retry loop forever.
- A throwing `ICfExecutor.TransferData` call.
- A 64-reader stress run where 15% of store reads throw `IOException` / cloud errors, followed by a clean SHA-256 verification pass.

### The fix

- Any store failure now fails only the still-demanded, 4 KB/EOF-aligned slices with a valid `STATUS_CLOUD_FILE_*` code (`CloudStoreException` keeps its code, timeouts map to `STATUS_CLOUD_FILE_REQUEST_TIMEOUT`, anything else maps to `STATUS_CLOUD_FILE_UNSUCCESSFUL`).
- A throwing `TransferData` fails only its slice and continues to the next.
- `WorkerLoopAsync` wraps `ProcessFileWorkAsync` in a last-resort `catch`, emits a structured `WorkerFault` event through `HydrantEventSource`, and keeps the worker alive.

---

## 2. The `0xC0000005` Access Violation Only Real `cldflt.sys` Could Catch

Our mock tests passed 100% — and on the very first live CI run on `windows-latest`, `hydrant.exe` crashed with `0xC0000005` (access violation).

The culprit was a single pointer in `OnFetchData`:

```csharp
// Bug: info.CorrelationVector points into kernel-managed callback memory
// that is ONLY valid while the FETCH_DATA callback is on the stack.
var ctx = new TransferContext(..., info.CorrelationVector, ...);
```

Hydrant enqueues fetches onto a `Channel<long>` and calls `CfExecute(TRANSFER_DATA)` milliseconds later on a worker thread. By then, `FETCH_DATA` had returned and `info.CorrelationVector` was a dangling pointer. Passing it back to `CfExecute` dereferenced freed memory inside `cldapi.dll`.

The `CorrelationVector` field in `CF_OPERATION_INFO` is optional. Setting it to `null` for asynchronous worker transfers eliminated the crash immediately.

---

## 3. Reused `TransferKey`s and Out-of-Order Per-File Workers

Once the provider stopped crashing, the live 64-reader torture harness (`FILE_FLAG_OVERLAPPED` + 35% random `CancelIoEx` + `--dehydrate-between-rounds`) caught two subtle data-integrity bugs:

1. **`TransferKey` reuse across files:** Once all handles on file A close, `cldflt.sys` can hand the same `TransferKey` to file B. If a slow store read for file A finished after file B started using that key, Hydrant transferred file A's bytes into file B. Fix: compare `Sha256Hex` (from `CF_CALLBACK_INFO.FileIdentity`) on every `EnqueueFetch` and `Cancel`; if the identity changes, retire the old `FileHydrationState`, cancel its in-flight reads, and create a fresh state (`TransferKeyReuseTests`).
2. **Per-file worker serialization:** Running multiple workers concurrently on the same file transferred chunks out of order, leaving all-zero 4 KB pages that `cldflt.sys` treated as hydrated. Allowing one worker per file at a time (`WorkerOwned = true`, while still hydrating different files in parallel) keeps transfers in file order (`PerFileOrderTests`).

---

## 4. `RequestKey == 0` on Real `cldflt.sys` (and the 60-Second Timeout)

Even after the fixes above, the live 64-reader torture still timed out with Win32 `426` (`ERROR_CLOUD_FILE_REQUEST_TIMEOUT`). Inspecting the live mount trace for a single failing file (`t-10-262147b.dat`) gave a four-line smoking gun:

```text
[00:09:01.161] FETCH  torture/t-10-262147b.dat req=[0..+262147] xfer=[0..+262147]
[00:09:01.162] FETCH  torture/t-10-262147b.dat req=[0..+262147] xfer=[0..+262147]
[00:09:01.163] CANCEL torture/t-10-262147b.dat req=[0..+266240] xfer=[0..+262147] (removed=262147B)
[00:09:01.164] SKIP   torture/t-10-262147b.dat req=[0..+65536]  xfer=[0..+0] (aborted in-flight store read)
```

Two readers had both requested `[0..+262147]`, and **real `cldflt.sys` sends `RequestKey == 0` on both `FETCH_DATA` and `CANCEL_FETCH_DATA`**. When Reader 1 cancelled, Hydrant saw `RequestKey == 0`, subtracted `[0..+262147]` from the boolean `IntervalSet`, and aborted the in-flight read — starving Reader 2 until the 60-second kernel timeout.

### The fix: reference-counted byte intervals

For unkeyed (`RequestKey == 0`) requests, `HydrationCoordinator` now tracks per-range demand counts in a sorted disjoint `DemandCounter`:
- Each `FETCH_DATA` increments the count on its aligned range by `+1`.
- Each `CANCEL_FETCH_DATA` decrements the inward-snapped range by `-1` and only abandons sub-ranges whose count reaches `0`.
- Completing or failing a slice clears its count on that range.

Result: the exact same 64-reader, 35%-cancel, 3-round live torture with `--dehydrate-between-rounds` dropped from 12 minutes of timeouts to **~0.25 seconds** with `ioErrors=0`, `hashMismatches=0`, and `stateErrors=0`.

---

## Bonus Finding: `CF_HYDRATION_POLICY_PARTIAL` and Unaligned Reads in `cldflt.sys`

While isolating single-reader failures, we also hit an undocumented `cldflt.sys` kernel behavior on Windows 11:
- Under `CF_HYDRATION_POLICY_PARTIAL`, reading an unaligned offset (`offset % 4 != 0`, such as `42905` or `5001`) across a partially-hydrated boundary fails in `ReadFile` with `ERROR_OFFSET_ALIGNMENT_VIOLATION` (`327`), even on a single synchronous `FileStream.Read` when `CfExecute(TRANSFER_DATA)` returns `S_OK`.
- Meanwhile, 4 KB-aligned partial reads (like reading 64 KB at 4 MiB of an 8 MiB file) work cleanly and hydrate strictly `65,536` bytes on disk.

So Hydrant's blocking live CI now proves both contracts explicitly on every push:
1. **`dehydrate-between-rounds` (`--policy full --hydrate-mode range`):** 64 concurrent overlapped readers, unaligned offsets, 35% `CancelIoEx`, 3 rounds with dehydration, full SHA-256 + `IN_SYNC` verification.
2. **`partial-range-exact` (`--policy partial --hydrate-mode range`):** 64 KB read at 4 MiB of an 8 MiB placeholder hydrates strictly `65,536` bytes on disk and dehydrates back to `0` bytes.

---

## Practical Takeaways for .NET + Windows Interop

1. **Diff your structs against the real C++ SDK headers in CI.** Hydrant compiles `tests/abi-check/abi_check.cpp` against `<cfapi.h>` with MSVC and diffs every `sizeof`, `offsetof`, and `CF_SIZE_OF_OP_PARAM` against `hydrant.exe --dump-abi`.
2. **Run the real minifilter in CI, not just mocks.** Hosted `windows-latest` runners allow Cloud Files sync roots. Neither the dangling `CorrelationVector` pointer nor the `RequestKey == 0` semantics showed up in mocks.
3. **Never let an unhandled exception kill a bounded worker silently.** Always fail the waiting kernel operation with a valid `STATUS_CLOUD_FILE_*` code and emit an `EventSource` fault so `dotnet-counters` and PerfView surface it immediately.
