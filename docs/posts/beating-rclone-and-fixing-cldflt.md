# From 39 MB/s to 1,515 MB/s in Pure .NET 11 NativeAOT — and Fixing a `cldflt.sys` Kernel Bug with a Custom Windows Minifilter

When I first benchmarked [Hydrant](https://github.com/emalinow-ctrl/hydrant) against `rclone mount` on a 2 GB local HTTP file on Windows 11 (`AMD Ryzen 7 5800X3D`), the results were humbling:

- Hydrant mounted fastest (`98 ms` vs. `166–186 ms` for `rclone`),
- **Sequential reads crawled at `39.1 MB/s`** — 34× slower than `rclone --vfs-cache-mode full` (`1,354.3 MB/s`),
- Random cold 64 KB reads sat at `19.4 MB/s`,
- Hydrant burned `12.16 ms/MB` of CPU and allocated `26.1 MB` of managed memory across a 280 MB read workload.

Worse, on persistent `--policy partial` mounts, Windows' own Cloud Files mini-filter driver (`cldflt.sys`) rejected ordinary odd-offset reads like `offset = 42,905` with **Win32 Error `327` (`ERROR_OFFSET_ALIGNMENT_VIOLATION`)** — *even after Hydrant's `CfExecute(TRANSFER_DATA)` returned `S_OK`*.

This post walks through how I measured every hop from `cldflt.sys` to the TCP socket and back, pushed Hydrant to **1,515.2 MB/s sequential** and **621.4 MB/s warm random** in pure `.NET 11` NativeAOT (zero external NuGet packages), and solved `cldflt.sys` Error `327`/`379` at both the user-mode and Windows kernel minifilter layers.

---

## Step 1: Instrument Every Hop Before Guessing

Before touching the hot path, I added `--trace-timing` (`HopTimingTracker` + `HydrantEventSource` Event 8 + `hydrant ctl timing` + a Windows Performance Recorder profile in `scripts/perf/hydrant.wprp`) to time every stage of a `FETCH_DATA` callback in microseconds:

| Hop | Baseline P50 (ms) | What Was Happening |
|---|---:|---|
| `demand_and_enqueue` | 0.000 | Recording demanded byte range |
| `http_first_byte` | 0.421 | `SocketsHttpHandler` + per-request `HttpRequestMessage`/`HttpResponseMessage` |
| `body_read` | 0.066 | Reading 64 KB chunks one at a time |
| `cf_execute` | **0.745** | Synchronous NTFS sparse-extent write on every `TRANSFER_DATA` |
| `trace_overhead` | **0.143** | Unbounded `ConcurrentQueue` + synchronous `Console.WriteLine` per chunk |

Three bottlenecks jumped off the screen immediately:
1. **Logging was on the hot path** (`0.143 ms` per 64 KB chunk).
2. **Every 1 MB sequential read was chopped into sixteen 64 KB transfers** (4,543 kernel round-trips instead of ~465).
3. **`CfExecute(TRANSFER_DATA)` was paying `0.75–1.20 ms` per transfer** to write sparse extents synchronously to NTFS.

---

## Step 2: Strip the Hot Path & Build a Zero-Alloc HTTP/1.1 Range Client

Staying strictly in `.NET 11` NativeAOT with zero external dependencies:

1. **Bounded async tracing & inline fast path:** Replaced the unbounded trace queue with a 4,096-entry ring buffer + background writer (`trace_overhead`: `0.143 → 0.001 ms`), pooled `CancellationTokenSource` via `TryReset()`, served full `RequiredLength` chunks up to 4 MiB, and added an inline synchronous fast path (`ServeSingleChunkInline`) on dedicated worker threads to eliminate thread-pool hand-off jitter (`worker_wakeup`: `0.001 ms`).
2. **Pinned Object Heap (`PinnedBufferPool`):** Allocated transfer buffers directly on the POH via `GC.AllocateUninitializedArray<byte>(size, pinned: true)` so `Socket.Receive` and `CfExecute(TRANSFER_DATA)` pay zero per-chunk GC pinning or relocation.
3. **Raw `Socket` HTTP/1.1 keep-alive client (`--http-client raw`):** Built `RawHttpRangeClient` directly on `Socket` + `SslStream` with SIMD `ReadOnlySpan<byte>` header parsing, pre-cached ASCII request prefixes, background socket warm-up, and `OptimizationPreference=Speed` in NativeAOT.
4. **6-stream parallel 2 MiB POH read-ahead:** Single-socket loopback HTTP capped sequential reads around `763 MB/s` (`http_first_byte` + single TCP stream bandwidth). After two consecutive contiguous `≥ 256 KB` reads, `RawHttpRangeClient` spins up 6 parallel keep-alive 2 MiB range fetches into pooled POH slots (12 MiB lookahead), tearing down immediately on any random seek.

That dropped `http_first_byte` P50 from `0.421 ms` to **`0.003 ms`** and `body_read` P50 to **`0.072 ms`** (a hot RAM copy).

---

## Step 3: `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` (`--streaming`)

By default (`CF_HYDRATION_POLICY_MODIFIER_NONE`), every `CfExecute(TRANSFER_DATA)` commits hydrated bytes into NTFS sparse extents and updates the placeholder's on-disk bitmap (`~1.20–1.48 ms` per transfer).

Adding `--streaming` (`CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED`) lets `cldflt.sys` stream hydrated pages directly into the Windows Cache Manager without synchronous NTFS sparse-extent writes:

- `cf_execute` P50 dropped **5–6×** (`1.48 ms → 0.27 ms`),
- `total_in_hydrant` P50 dropped to **`0.656 ms`**,
- **Head-to-head Windows 11 results (2 GB file, `bytes_ok: true`):**

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| **Hydrant 0.8.0 (`--policy progressive --http-client raw --streaming`)** | **77** | 9.8 | **66.2** | **621.4** | **1,515.2** | **0** |
| **Hydrant 0.8.0 (`--policy partial --http-client raw`)** | **58** | **2.9** | 22.7 | 168.3 | **541.9** | 267 |
| Hydrant 0.7.0 (baseline) | 98 | 15.9 | 19.4 | 142.8 | 39.1 | 267 |
| `rclone-off` (`--vfs-cache-mode off`) | 166 | 2.7 | 25.0 | 27.2 | 515.8 | 0 |
| `rclone-full` (`--vfs-cache-mode full`) | 186 | 2.1 | 15.9 | 229.7 | 1,354.3 | 138 |

For users who also want **persistent local disk caching across reboots**, rewriting `TieredCacheBlobStore` (`--cache-dir`) to use pooled `RandomAccess.Read`/`Write`, `stackalloc` SHA-256 verification, contiguous miss coalescing, and 4-way parallel multi-block reads cut allocations by **97.2%** and pushed warm-after-remount sequential reads from `193.9 MB/s` to **`1,024.9 MB/s`** (`0.8 ms` first read, `0.000 ms` HTTP).

---

## Step 4: Isolating & Fixing `cldflt.sys` Win32 Error `327` and `379`

On Windows 11 (`10.0.26200`), on-demand placeholders (`PARTIAL` and `PROGRESSIVE`) fail cached `ReadFile` calls at non-4-byte-aligned offsets (`offset % 4 != 0`) whenever the read straddles an already-resident 4 KB boundary into unhydrated space — returning **Win32 Error `327`** (`STATUS_INVALID_OFFSET_ALIGNMENT`) *even after `CfExecute(TRANSFER_DATA)` returns `S_OK`*.

To rule out any `.NET` runtime involvement before filing a bug to Microsoft, I wrote a zero-dependency C++ reproduction ([`repros/msft-cldflt-327/repro_cldflt_327.cpp`](../../repros/msft-cldflt-327/repro_cldflt_327.cpp), pure `<cfapi.h>` + `cldapi.lib`) testing back-to-back straddling reads across all five policy combinations:

| Policy & Modifier | Back-to-back odd `@42905` (`%4==1`) | Control `@42904` (`%4==0`) | With `hydrantflt.sys` (`370050`) |
|---|---|---|---|
| `PARTIAL` (persistent) | FAIL (`Win32 327`, `CfExec=S_OK`) | PASS | **PASS** |
| `PROGRESSIVE` (persistent) | FAIL (`Win32 327`, `CfExec=S_OK`) | PASS | **PASS** |
| `PARTIAL + STREAMING` | FAIL while resident (`Win32 327`); PASS once evicted (`0 B` on NTFS) | PASS | **PASS** |
| `PROGRESSIVE + STREAMING` | FAIL while resident (`Win32 327`); PASS once evicted (`0 B` on NTFS) | PASS | **PASS** |
| `FULL` | PASS | PASS | **PASS** |

The C++ probe uncovered a crucial nuance: `--streaming` (`STREAMING_ALLOWED`) avoids permanent on-disk NTFS sparse boundaries (so cold reads after Cache Manager eviction succeed), whereas back-to-back straddling reads while the first page is still resident in Cache Manager RAM hit the exact same 4-byte (`DWORD`) `ByteOffset` alignment bug inside `cldflt.sys`. On stock Windows 11, `--policy full` is the safe choice for arbitrary odd-offset readers.

### Fixing `PARTIAL` & `PROGRESSIVE` in Kernel Mode: `hydrantflt.sys`
For workloads that want **true on-demand `PARTIAL` hydration** *and* arbitrary 1-byte-unaligned reads, I built an experimental Windows File System Minifilter (`drivers/hydrantflt/hydrantflt.c`) attached at altitude **`370050`** (`FSFilter Activity Monitor`, strictly above `CldFlt` at `180451`):

1. **Zero `PostCreate` overhead:** Lazily queries `FileBasicInformation` on the first unaligned cached read and caches `IsCloudPlaceholder` in `FLT_STREAM_CONTEXT`.
2. **4 KB bounce read:** Converts Fast I/O via `FLT_PREOP_DISALLOW_FASTIO`, clamps the 4 KB-rounded read to `EndOfFile` (`FileStandardInformation`), calls `FltReadFile` downward into `cldflt.sys`, copies the exact odd slice into the caller's locked MDL, and completes the IRP with `FLT_PREOP_COMPLETE`.
3. **Three real kernel bugs caught during live stress testing & security review:**
   - **`NT_SUCCESS(STATUS_PENDING)` is `TRUE`:** Issuing synchronous `FltReadFile` directly on a `FILE_FLAG_OVERLAPPED` (`!FO_SYNCHRONOUS_IO`) `FileObject` could either return `STATUS_CLOUD_FILE_NOT_SUPPORTED` (`Win32 379`) or return `STATUS_PENDING` (causing a race on `bounceBuf`). Fix: always route `!FO_SYNCHRONOUS_IO` handles through an internal synchronous kernel handle (`FltCreateFileEx(..., FILE_SYNCHRONOUS_IO_NONALERT)`).
   - **Rename/symlink TOCTOU:** After `FltCreateFileEx`, verify `syncFileObj->FsContext == FltObjects->FileObject->FsContext` so a concurrent rename can never leak bytes from a different file.
   - **Strict user-buffer locking & zeroed NX pool:** Never fall back to raw `UserMode` `ReadBuffer` if `FltLockUserBuffer` fails; call `ExInitializeDriverRuntime(DrvRtPoolNxOptIn)` and `RtlZeroMemory` on every `NonPagedPoolNx` bounce allocation; guard 64-bit offset rounding against integer overflow.

With `hydrantflt.sys` attached at `370050` on live Windows 11 (`10.0.26200`), persistent `--policy partial` (no `--streaming`) passed `Repro327`, `Repro379`, and **200/200 random odd-offset sync + overlapped async reads** byte-for-byte.

---

Everything is open-source (MIT) at [github.com/emalinow-ctrl/hydrant](https://github.com/emalinow-ctrl/hydrant).
