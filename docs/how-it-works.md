# How Hydrant works

The deep version, for contributors and anyone curious about `cldflt.sys`. The friendly overview is in the [README](../README.md).

**Zero-dependency NativeAOT `.NET 11` Windows Cloud Files API (`cfapi.h` / `cldapi.dll`) placeholder provider — mount remote multi-GB `.zip` / `ZIP64` archives, HuggingFace Hub repos, or `HTTP 206` URLs instantaneously and hydrate exact 4 KB-aligned byte ranges on demand under concurrent reads and racing sub-range cancels.**

[![CI](https://github.com/emalinow-ctrl/hydrant/actions/workflows/ci.yml/badge.svg)](https://github.com/emalinow-ctrl/hydrant/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](../LICENSE)


---

## Why This Exists (and Why Naive Providers Break)

Most Cloud Files demos hydrate the entire file on first read, ignore the `cldflt.sys` alignment rules, or abort an entire file when one reader cancels. Hydrant focuses on the hard kernel contract of `cldflt.sys`:

1. **The 4 KB + EOF Alignment Rule (`CF_OPERATION_PARAMETERS.TransferData`)**
   - Every `TRANSFER_DATA` call — **including failures** — must have `Offset % 4096 == 0`.
   - `Length` must also be 4 KB-aligned **except** when `Offset + Length >= FileSize` (EOF).
   - Wrong `ParamSize` (must be `CF_SIZE_OF_OP_PARAM(TransferData) = 40` bytes on x64, not `sizeof(CF_OPERATION_PARAMETERS) = 48`) or unaligned mid-file lengths fail with `ERROR_CLOUD_FILE_INVALID_REQUEST` (`0x8007017C`).
   - Any failure `CompletionStatus` outside `STATUS_CLOUD_FILE_*` (`0xC000CF00..0xC000CFFF`) is silently flattened to `STATUS_CLOUD_FILE_UNSUCCESSFUL`.

2. **Sub-Range `CANCEL_FETCH_DATA` Concurrency**
   - When multiple overlapping reads hit the same placeholder, `cldflt.sys` can send a `CANCEL_FETCH_DATA` covering only a **strict subset** of the original `FETCH_DATA.RequiredFileOffset..RequiredLength`.
   - A naive per-fetch `CancellationToken` cancels bytes other readers still need.
   - Hydrant tracks active demand per `TransferKey` as a canonical sorted disjoint **`IntervalSet`**:
     - `FETCH_DATA` snaps the required range outward to valid 4 KB / EOF bounds and adds it to `ActiveDemand`.
     - `CANCEL_FETCH_DATA` snaps inward (`RangeMath.SnapCancelInward`) so surviving left/right sibling ranges stay 4 KB-aligned, subtracts from `ActiveDemand`, and cancels in-flight store `CancellationTokenSource`s only when the entire claimed chunk loses demand.
     - When a chunk read returns after a partial cancel, Hydrant atomically intersects the chunk with `ActiveDemand`, slices out the abandoned bytes, and calls `CfExecute` strictly for the surviving aligned sub-ranges.

3. **`CF_HYDRATION_POLICY_PARTIAL` vs. `PROGRESSIVE`**
   - `PROGRESSIVE` unblocks the user read early **but keeps hydrating the rest of the file in the background** until handle close.
   - `PARTIAL` serves only requested ranges with no background full hydration. Note: on Windows, Microsoft Q&A reports that the kernel combines provider and application policies as `max(provider, app)`, and some shell/media apps open with default `PROGRESSIVE`; Hydrant logs requested vs. transferred ranges explicitly so you can observe the kernel's exact callback stream.

4. **Zero-Reflection NativeAOT Interop**
   - Pure `[LibraryImport("cldapi.dll")]`, `[LibraryImport("kernel32.dll")]`, `[LibraryImport("advapi32.dll")]`, `[UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]` callbacks, and source-generated `JsonSerializerContext`.
   - Zero `[ComImport]`, zero `Marshal.GetFunctionPointerForDelegate`, zero Electron/WebView2, zero external NuGet dependencies in `src/`.

---

## Architecture

```text
  User / Explorer / 64 Overlapped Win32 Readers
                        │
                   cldflt.sys
                        │  FETCH_DATA / CANCEL_FETCH_DATA / NOTIFY_DEHYDRATE
                        ▼
        Hydrant.Interop (LibraryImport + UnmanagedCallersOnly)
                        │  48B FileIdentity ("HYDR" + size + SHA-256)
                        ▼
       HydrationCoordinator (Hydrant.Core)
         ├─ Per-TransferKey IntervalSet (ActiveDemand \ InFlight)
         ├─ RangeMath (4 KB / EOF align, inward cancel snap, chunker)
         ├─ Pre-arrival RequestKey cancel tracking
         └─ Bounded worker pool ──► IBlobStore (CAS + FaultInjectingStore)
                        │
                        ▼
       Win32CfExecutor (ParamSize=40 + ValidateTransferRange guard)
                        │
                   CfExecute(TRANSFER_DATA)
```

| Project | Target | Purpose |
|---|---|---|
| `src/Hydrant.Core` | `net11.0` | Cross-platform, AOT-safe spine: `RangeMath`, `IntervalSet`, `HydrationCoordinator` (`ArrayPool` + ref-counted demand), `HttpRangeBlobStore`, `RemoteZipBlobStore`, `ContentAddressedStore`, `HydrantEventSource` |
| `src/Hydrant.Interop` | `net11.0` | Exact `cfapi.h` enums/structs, `LibraryImport` bindings (`cldapi`, `kernel32`, `advapi32`), `CfCallbackBridge`, NativeAOT-safe `CfAbi.DumpAbiLayout()` |
| `src/Hydrant.Cli` | `net11.0-windows` | Single-file NativeAOT CLI (`hydrant.exe`): `mount-zip`, `mount-hf`, `mount-http`, `mount`, `init-store`, `unmount`, `status`, `dehydrate`, `pin`, `unpin`, `torture`, `shell-probe`, `--dump-abi` |
| `tests/Hydrant.Tests` | `net11.0` | 50 unit, property, allocation, HTTP Range / HuggingFace / Remote ZIP, worker fault-tolerance, `TransferKey` reuse, and 64-reader stress tests |
| `tests/abi-check/abi_check.cpp` | MSVC (`windows-latest`) | Compiles against real Windows SDK `<cfapi.h>` / `<ntstatus.h>` in CI and diffs byte-for-byte against `hydrant.exe --dump-abi` |
| `benchmarks/Hydrant.Benchmarks` | `net11.0` | BenchmarkDotNet `[MemoryDiagnoser]` suite + 2-second `--quick` Markdown latency/throughput/allocation report |

---

## Instant Remote Mounts (`mount-zip`, `mount-hf`, `mount-http`)

Mount multi-gigabyte remote archives and repositories into Windows Explorer / PowerShell in under a second with **0 upfront payload bytes downloaded**:

```powershell
# 1. Mount a remote multi-GB .zip / ZIP64 archive (fetches only the ~65 KB Central Directory tail via HTTP 206)
.\hydrant.exe mount-zip https://example.com/datasets/archive.zip C:\Archive --policy partial

# 2. Mount an entire HuggingFace Hub model or dataset repository (--token or $env:HF_TOKEN for gated repos)
.\hydrant.exe mount-hf openai-community/gpt2 C:\Models\gpt2 --type model --revision main

# 3. Mount any HTTP 206 URL (S3 presigned URL, CDN file, or multi-file JSON manifest)
.\hydrant.exe mount-http https://example.com/weights/shard-00.safetensors C:\Weights
```

- **O(1) random-access inside remote `.zip` files:** `STORED` entries hydrate exact 4 KB-aligned byte ranges directly from inside the remote archive; `CANCEL_FETCH_DATA` aborts in-flight HTTP socket reads in `< 1 ms`. `DEFLATE` entries stream-inflate on demand with a bounded LRU cache.
- **Consistency & resilience:** Captures strong `ETag`s at mount time (`STATUS_CLOUD_FILE_NOT_IN_SYNC` if mutated mid-hydration) and retries transient `429`/`5xx` responses with `Retry-After` backoff.

---

## Measured Performance & Zero-Allocation Hot Path

`HydrationCoordinator` rents chunk buffers from `ArrayPool<byte>.Shared` and `ContentAddressedStore` reads via `RandomAccess.Read` into caller-owned `Memory<byte>`, eliminating per-chunk `byte[]` and `FileStream` / IOCP `ThreadPoolBoundHandle` allocations (`dotnet run -c Release --project benchmarks/Hydrant.Benchmarks -- --quick`):

| Benchmark (`.NET 11`, Windows 11 x64) | Mean Latency | Throughput | Managed Alloc / Op |
|---|---:|---:|---:|
| `RangeMath.AlignRequiredRange` + `IsValidTransferRange` | `22.2 ns` | — | **`0 B`** |
| `IntervalSet` 8-way coalesce + sub-range cancel | `787.2 ns` | — | `144 B` |
| `ContentAddressedStore` legacy `byte[]` read (64 KB) | `72.49 us` | `0.84 GiB/s` | `64.53 KiB` |
| `ContentAddressedStore` pooled `RandomAccess` read (64 KB) | **`49.68 us`** | **`1.23 GiB/s`** | **`520 B` (-99.2%)** |
| `HydrationCoordinator` 16 MiB end-to-end (256 × 64 KB) | **`2.73 ms`** | **`5.73 GiB/s`** | `247.73 KiB` (0 chunk buffers) |

---

## What's Verified in CI vs. Locally on Windows 11

- **CI (`ubuntu-latest` & `windows-latest`, blocking on every push):**
  - 50 cross-platform unit tests, 1,000-case `RangeMath` property checks, pooled-read allocation guards, HTTP Range / HuggingFace / Remote ZIP tests, worker fault tolerance, `TransferKey` reuse, unkeyed multi-reader cancel tests, and `EventSource` counter/event tests.
  - **64-reader mock stress suite x5** on both Linux and Windows, including injected disk and network errors and SHA-256 verification.
  - **Live `cldflt.sys` verification on `windows-latest` (3 blocking jobs):**
    - `dehydrate-between-rounds`: 64 concurrent overlapped readers, 35% `CancelIoEx`, 3 rounds with dehydration between rounds, and SHA-256 + `IN_SYNC` verification (`--policy full --hydrate-mode range`).
    - `partial-range-exact`: verifies reading 64 KB at 4 MiB of an 8 MiB placeholder under `--policy partial --hydrate-mode range` hydrates strictly `65,536` bytes on disk and dehydrates cleanly back to `0` bytes.
    - `remote-zip-http`: mounts a 16 MiB remote `.zip` over HTTP 206 Range via `hydrant mount-zip` against real `cldflt.sys`, verifying Central-Directory-only mount (`~65 KB` fetched) + 64 KB mid-entry `.safetensors` scrub + `DEFLATE` entry read.
  - Real Windows SDK `<cfapi.h>` C++ vs. NativeAOT `hydrant.exe --dump-abi` byte-for-byte struct/offset/`CF_SIZE_OF_OP_PARAM` proof.
  - NativeAOT single-file publish for `win-x64` and `win-arm64` (0 warnings, `TreatWarningsAsErrors=true`).
- **Local Windows 11 NTFS:**
  - Explorer cloud status icons (sparse MSIX or registry spike), right-click "Free up space", 2 GB media scrubbing, and live `dotnet-counters` / PerfView sessions.

---

## Observability (`dotnet-counters` & PerfView)

Hydrant emits NativeAOT-safe ETW / EventPipe events and live counters from `HydrantEventSource` (`Hydrant-Provider`):

```powershell
# Monitor live hydration counters while `hydrant mount` is running
dotnet-counters monitor --process-id <hydrant-pid> --counters Hydrant-Provider

# Capture a trace for PerfView / Visual Studio / Speedscope
dotnet-trace collect --process-id <hydrant-pid> --providers Hydrant-Provider
```

Exposed counters: `transfer-latency-ms`, `bytes-requested`, `bytes-transferred`, `bytes-cancelled-skipped`, `transfer-failures`, `total-bytes-requested`, `total-bytes-transferred`, `total-fetches`, `total-cancels`.

---

## Engineering Write-Ups & Release Notes

- **Kernel reference:** [The Unofficial `cldflt.sys` Field Guide](cldflt-field-guide.md) — 7 empirically verified rules & traps (`ParamSize = 40 vs 48`, `CorrelationVector` lifetime, `RequestKey == 0` cancel starvation, `PARTIAL` policy `Win32 327`, and more)
- **Engineering post:** [Debugging Hydrant: Silent Worker Death, Stale Kernel Pointers, and Real `cldflt.sys` Quirks](posts/worker-crash-and-cldflt-lessons.md)
- **Release notes:** [v0.2.0](release-notes/v0.2.0.md) · [v0.1.0](release-notes/v0.1.0.md)
- **License:** [MIT](../LICENSE)

---

## Quick Start on Windows 11

```powershell
# 1. Initialize local CAS store (10,000 small files + 2 GB scrub file + 16 unaligned torture files)
.\hydrant.exe init-store D:\hydrant-store --small-files 10000 --large-file-mb 2048 --torture-files 16

# 2. Mount sync root (range-exact hydration with optional fault/latency injection)
.\hydrant.exe mount D:\hydrant-store C:\Hydrant --policy partial --hydrate-mode range --latency-ms 15 --jitter-ms 10

# 3. Inspect placeholder state (logical size vs. 0 bytes on disk)
.\hydrant.exe status C:\Hydrant\media\scrub-demo-2gb.bin

# 4. Run the 64-reader overlapped I/O + CancelIoEx torture harness & SHA-256 verification
.\hydrant.exe torture C:\Hydrant --store D:\hydrant-store --readers 64 --cancel-rate 0.35 --rounds 3 --seed 42 --dehydrate-between-rounds

# 5. Clean unmount (reverts hydrated files, removes dehydrated placeholders)
.\hydrant.exe unmount C:\Hydrant
```

Or run the scripted 60-second demo:

```powershell
.\scripts\demo.ps1 -HydrantExe .\hydrant.exe
```

---

## Day-1 Explorer Integration Spike

`CfRegisterSyncRoot` registers with `cldflt.sys` only — not with the Windows Shell navigation pane or context menus. Probe the three integration modes on Windows 11:

```powershell
.\hydrant.exe shell-probe C:\Hydrant --mode check

# Option A (recommended): Sparse MSIX external-location package (requires Developer Mode)
.\packaging\register-sparse.ps1 -ExternalLocation (Split-Path -Parent (Resolve-Path .\hydrant.exe))

# Option B (Admin, reversible): HKLM SyncRootManager registry entry
.\hydrant.exe shell-probe C:\Hydrant --mode register-registry
.\hydrant.exe shell-probe C:\Hydrant --mode unregister-registry
```

The core hydration engine, `attrib` inspection, `dehydrate`/`pin`, and `hydrant torture` work in unpackaged mode without Explorer shell icons.

---

## Intentional Scope Limits

- **Read-only hydration engine:** Hydrant implements read-path cloud hydration (`HTTP 206` URLs, HuggingFace Hub repos, remote `.zip`/`ZIP64` archives, and local content-addressed stores with `FaultInjectingStore`). Upload/write-back, bidirectional sync, and conflict resolution are intentionally out of scope.
- **`CF_HYDRATION_POLICY_PARTIAL` unaligned reads:** Windows `cldflt.sys` rejects unaligned mid-file `ReadFile` offsets (`offset % 4 != 0`) across partially-hydrated boundaries with `ERROR_OFFSET_ALIGNMENT_VIOLATION` (`327`); use `--policy partial` for 4 KB-aligned readers/scrubbers and `--policy full` for arbitrary unaligned Win32 callers (see [Trap 7 in the Field Guide](cldflt-field-guide.md)).
