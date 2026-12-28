# Hydrant

**NativeAOT `.NET 11` Windows Cloud Files API (`cfapi.h` / `cldapi.dll`) placeholder provider that hydrates exact byte ranges on demand under concurrent reads and racing sub-range cancels.**

[![CI](https://github.com/emalinow-ctrl/hydrant/actions/workflows/ci.yml/badge.svg)](https://github.com/emalinow-ctrl/hydrant/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

<!-- demo GIF: record with docs/demo-script.md, then replace this line with ![Hydrant demo](docs/demo.gif) -->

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
| `src/Hydrant.Core` | `net11.0` | Cross-platform, AOT-safe spine: `RangeMath`, `IntervalSet`, `HydrationCoordinator`, `ContentAddressedStore`, `FaultInjectingStore`, `FileIdentityCodec`, `CloudStatus`, `HydrationTraceLog` |
| `src/Hydrant.Interop` | `net11.0` | Exact `cfapi.h` enums/structs, `LibraryImport` bindings (`cldapi`, `kernel32`, `advapi32`), `CfCallbackBridge`, NativeAOT-safe `CfAbi.DumpAbiLayout()` |
| `src/Hydrant.Cli` | `net11.0-windows` | Single-file NativeAOT CLI (`hydrant.exe`): `init-store`, `mount`, `unmount`, `status`, `dehydrate`, `pin`, `unpin`, `torture`, `shell-probe`, `--dump-abi` |
| `tests/Hydrant.Tests` | `net11.0` | ABI layout tests, `RangeMath` edge-case & 1,000-case property tests, `IntervalSet` tests, 64-reader mock torture & sub-range cancel suite, gated live `cldflt.sys` integration test |
| `tests/abi-check/abi_check.cpp` | MSVC (`windows-latest`) | Compiles against real Windows SDK `<cfapi.h>` / `<ntstatus.h>` in CI and diffs byte-for-byte against `hydrant.exe --dump-abi` |

---

## What's Verified in CI vs. Locally on Windows 11

- **CI (`ubuntu-latest` & `windows-latest`, blocking on every push):**
  - Cross-platform unit tests, 1,000-case `RangeMath` property checks, `IntervalSet` tests, worker fault tolerance, `TransferKey` reuse, unkeyed multi-reader cancel tests, and `EventSource` counter/event tests.
  - **64-reader mock stress suite x5** on both Linux and Windows, including injected disk and network errors and SHA-256 verification.
  - **Live `cldflt.sys` verification on `windows-latest`:**
    - `dehydrate-between-rounds`: 64 concurrent overlapped readers, 35% `CancelIoEx`, 3 rounds with dehydration between rounds, and SHA-256 + `IN_SYNC` verification (`--policy full --hydrate-mode range`).
    - `partial-range-exact`: verifies reading 64 KB at 4 MiB of an 8 MiB placeholder under `--policy partial --hydrate-mode range` hydrates strictly `65,536` bytes on disk and dehydrates cleanly back to `0` bytes.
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

## Engineering Write-Up & Release Notes

- **Engineering post:** [Debugging Hydrant: Silent Worker Death, Stale Kernel Pointers, and Real `cldflt.sys` Quirks](docs/posts/worker-crash-and-cldflt-lessons.md)
- **Release notes:** [v0.1.0](docs/release-notes/v0.1.0.md)
- **License:** [MIT](LICENSE)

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

## What's Faked

- **The "cloud" backend:** `ContentAddressedStore` stores immutable blobs locally at `blobs/<xx>/<sha256>` with a source-generated `manifest.json`. `FaultInjectingStore` adds seeded latency, jitter, and `STATUS_CLOUD_FILE_*` errors.
- **No network transport, auth, upload/write-back, or conflict resolution.** Hydrant is intentionally scoped to the hardest local contract: range-exact hydration, 4 KB / EOF correctness, and cancel-safe concurrency verified by SHA-256 and placeholder state.
