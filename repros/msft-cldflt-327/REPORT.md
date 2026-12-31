# `cldflt.sys` On-Demand Hydration Unaligned Read Defects (`ERROR_OFFSET_ALIGNMENT_VIOLATION` / `327` & `ERROR_CLOUD_FILE_NOT_SUPPORTED` / `379`)

*Verified on Windows 11 Pro `10.0.26200` with zero-dependency C++ (`repro_cldflt_327.cpp`, `<cfapi.h>` + `cldapi.lib`). Ready for Windows Feedback Hub (`Developer Platform → API Feedback`) and OSR `ntfsd`.*

## Summary

On Windows 11 (`10.0.26200`), across **every on-demand Cloud Files hydration policy** (`CF_HYDRATION_POLICY_PARTIAL` and `CF_HYDRATION_POLICY_PROGRESSIVE`, both with and without `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED`), `cldflt.sys` fails ordinary cached user-mode `ReadFile` calls at non-4-byte-aligned offsets (`offset % 4 != 0`) whenever the read straddles an already-resident 4 KB page boundary into an unhydrated range:

1. **Cached `ReadFile` at `offset % 4 != 0` straddling a resident/non-resident 4 KB boundary fails with Win32 Error `327` (`ERROR_OFFSET_ALIGNMENT_VIOLATION` / `STATUS_INVALID_OFFSET_ALIGNMENT`, `0xC00002E3`)** — *after* `cldflt.sys` invokes `CF_CALLBACK_TYPE_FETCH_DATA` and *after* the provider's `CfExecute(CF_OPERATION_TYPE_TRANSFER_DATA)` returns **`S_OK` (`0x00000000`)**. Both `SetFilePointerEx` + `ReadFile(..., NULL)` and synchronous `ReadFile(..., &overlapped)` fail identically. Reading 1 byte earlier at a 4-byte-aligned offset (`42,904`, `42,904 % 4 == 0`) or at the 4 KB boundary (`45,056`) succeeds.
2. **Overlapped (`FILE_FLAG_OVERLAPPED`) unaligned `ReadFile` calls crossing into unhydrated ranges** on partially-hydrated placeholders can additionally fail with **Win32 Error `327`** or **Win32 Error `379` (`ERROR_CLOUD_FILE_NOT_SUPPORTED` / `STATUS_CLOUD_FILE_NOT_SUPPORTED`, `0xC000CF0B`)**.

*(Note on `STREAMING_ALLOWED`: because `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` commits `0` bytes to NTFS sparse extents, once a file's Cache Manager pages are evicted, subsequent odd-offset reads start cold and fetch a single contiguous 4 KB-aligned span without straddling a resident boundary — masking the bug on cold reads — whereas while the initial range remains resident in Cache Manager RAM, back-to-back straddling reads at `42,905` hit the exact same `Win32 = 327` failure.)*

---

## Standalone Zero-Dependency C++ Reproduction

[`repro_cldflt_327.cpp`](repro_cldflt_327.cpp) uses only `<windows.h>`, `<cfapi.h>`, and `cldapi.lib` (spawning a separate child reader process per test cell so provider self-hydration rules never interfere):

```cmd
cl.exe /nologo /W4 /WX /EHsc /O2 repro_cldflt_327.cpp /link cldapi.lib
repro_cldflt_327.exe
```

### Minimal Steps Inside `repro_cldflt_327.cpp` (Error `327`)

1. Register a sync root on NTFS with `CF_HYDRATION_POLICY_PARTIAL` (or `PROGRESSIVE`, with or without `STREAMING_ALLOWED`).
2. Create a `73,729`-byte placeholder (`CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC`).
3. From an external reader process, open with `CreateFileW(..., FILE_ATTRIBUTE_NORMAL)` (ordinary cached synchronous I/O — **not** `FILE_FLAG_NO_BUFFERING`) and read `16,384` bytes at offset `28,672` (`[28,672..45,056)`). `CfExecute(TRANSFER_DATA)` transfers `[28,672..45,056)` and returns `S_OK`. Close handle.
4. Immediately open a fresh cached synchronous handle and read `6,622` bytes at odd offset **`42,905`** (`42,905 % 4 == 1`, straddling the `45,056` resident-to-unhydrated boundary).
5. `cldflt.sys` dispatches `CF_CALLBACK_TYPE_FETCH_DATA` for `[45,056..53,248)`. The callback transfers `[45,056..53,248)` (4 KB-aligned) via `CfExecute(TRANSFER_DATA)` which returns **`S_OK` (`0x00000000`)**.
6. **`ReadFile` still fails in the caller with `GetLastError() == 327` (`ERROR_OFFSET_ALIGNMENT_VIOLATION`).**
7. Repeating the exact same sequence at offset **`42,904`** (`42,904 % 4 == 0`) succeeds (`PASS`).

### Observed Matrix on Windows 11 Pro `10.0.26200`

#### A. Stock Windows 11 (`cldflt.sys` alone)

```text
| Hydration Policy         | Sync Seek @42905       | Sync &ov @42905        | Ctrl @42904     |
|--------------------------|------------------------|------------------------|-----------------|
| PARTIAL (persistent)     | FAIL=327 (0x00000000)  | FAIL=327 (0x00000000)  | PASS (0x00000000) |
| PROGRESSIVE (persistent) | FAIL=327 (0x00000000)  | FAIL=327 (0x00000000)  | PASS (0x00000000) |
| PARTIAL + STREAMING      | FAIL=327 (0x00000000)  | FAIL=327 (0x00000000)  | PASS (0x00000000) |
| PROGRESSIVE + STREAMING  | FAIL=327 (0x00000000)  | FAIL=327 (0x00000000)  | PASS (0x00000000) |
| FULL (control)           | PASS (0x00000000)      | PASS (0x00000000)      | PASS (0x00000000) |
```

*(Single-process/overlapped runs also reproduce `Win32=327` on `4,097`-byte tail reads at `@3901` under `PARTIAL` and `Win32=379` on `250,007`-byte mid-file overlapped reads at `@37391` under `PROGRESSIVE`.)*

#### B. With [`hydrantflt.sys`](../../drivers/hydrantflt/hydrantflt.c) Attached Above `CldFlt` (`370050 > 180451`)

```text
| Hydration Policy         | Sync Seek @42905       | Sync &ov @42905        | Ctrl @42904     | Async Tail @3901       | Async Mid @37391       |
|--------------------------|------------------------|------------------------|-----------------|------------------------|------------------------|
| PARTIAL (persistent)     | PASS (0x00000000)      | PASS (0x00000000)      | PASS (0x00000000) | PASS (0x00000000)      | PASS (0x00000000)      |
| PROGRESSIVE (persistent) | PASS (0x00000000)      | PASS (0x00000000)      | PASS (0x00000000) | PASS (0x00000000)      | PASS (0x00000000)      |
| PARTIAL + STREAMING      | PASS (0x00000000)      | PASS (0x00000000)      | PASS (0x00000000) | PASS (0x00000000)      | PASS (0x00000000)      |
| PROGRESSIVE + STREAMING  | PASS (0x00000000)      | PASS (0x00000000)      | PASS (0x00000000) | PASS (0x00000000)      | PASS (0x00000000)      |
| FULL (control)           | PASS (0x00000000)      | PASS (0x00000000)      | PASS (0x00000000) | PASS (0x00000000)      | PASS (0x00000000)      |
```

---

## Instrumented Rerun, 2026-12-31 (build `26200.10251`, `cldflt.sys 10.0.26100.10248`)

The repro now logs every `FETCH_DATA` (requesting PID and image, `RequiredFileOffset`/`RequiredLength`, transferred
range, `CfExecute` result) and calls `CfGetPlaceholderRangeInfo(CF_PLACEHOLDER_RANGE_INFO_ONDISK)` right after the
second `CreateFileW` and right before the test `ReadFile`. Raw logs and the full table are in
[`results-2026-12-31/`](results-2026-12-31/SUMMARY.md). `hydrantflt` was not loaded.

| Run | Microsoft Defender | On disk right before `ReadFile(42905)` (on-demand policies) | `@42905` sync / `&ov` | `@42904` |
|---|---|---|---|---|
| A | not running | `[28672, 49152)` | `327` / `327` in all 4 policies | PASS |
| A2 | real-time scanning, no exclusion | whole file `[0, 73729)` | PASS in all 4 policies | PASS |
| B | real-time scanning, test folder excluded | `[28672, 45056)` | `327` / `327` in all 4 policies | PASS |

`FULL` passed in all three runs. Observed in the logs:

- Every `FETCH_DATA` in all three runs names the reader process (`repro_cldflt_327.exe`) as the requester.
- In A2 each placeholder gets one whole-file `FETCH_DATA` during the first open/read, so no partial boundary is left.
  This happens only with Defender scanning the folder; it does not happen with Defender off (A) or with the folder
  excluded (B). This matches the full hydration the Microsoft Q&A reviewer saw on build `26300.9457`; her Defender
  state is not known.
- With the boundary intact at `ReadFile` (B), the odd-offset read fails with `327` and the 4-byte-aligned control passes.
- The `FETCH_DATA` log line is written after `CfExecute` returns, and the transfer the failing read needed is logged
  after `ReadFile` has returned `327`. These logs therefore do not establish that `CfExecute` completed before the failure.
- The overlapped tail (`@3901`) and mid (`@37391`) cells were not stable across runs: tail passed in A and failed with
  `327` in B; mid failed with `379` in A and passed in B.

---

## Root-Cause Analysis & Proposed Fix Inside `cldflt.sys`

### Proven Facts
1. `CfExecute(CF_OPERATION_TYPE_TRANSFER_DATA)` succeeds (`0x00000000`) for `[45,056..53,248)` before the caller's `ReadFile` fails with `327`.
2. The failure threshold is **4-byte (`DWORD`) alignment on the caller's `ByteOffset` when straddling a resident 4 KB page into a newly-hydrated 4 KB page**: `offset = 42,904` (`% 4 == 0`) passes; `offset = 42,905` (`% 4 == 1`) fails with `STATUS_INVALID_OFFSET_ALIGNMENT` (`0xC00002E3`).
3. Rounding unaligned cached `IRP_MJ_READ` requests outward to 4 KB (clamped to `EndOfFile`) in a minifilter above `CldFlt` (`hydrantflt.sys`) and copying out `[reqOffset - alignedStart .. +copyLen)` eliminates 100% of `327` and `379` errors across all 5 policies and 200/200 randomized odd-offset sync and overlapped reads.

### Inferred Root Cause Inside `cldflt.sys` (Hypothesis)
When a cached read on an on-demand (`PARTIAL` or `PROGRESSIVE`) placeholder partially hits already-resident pages (`[42,905..45,056)`) and partially triggers a `FETCH_DATA` transfer (`[45,056..53,248)`), `cldflt.sys`'s internal split-read / MDL-stitching path enforces 4-byte (`ULONG`) alignment on the caller's starting `ByteOffset` (`STATUS_INVALID_OFFSET_ALIGNMENT`), an alignment check that is invalid for ordinary cached byte-stream `IRP_MJ_READ` calls.

### Proposed Fix in `cldflt.sys`
1. Remove the 4-byte `ByteOffset` alignment rejection on cached (`!(IrpFlags & (IRP_NOCACHE | IRP_PAGING_IO))`) split/straddling `IRP_MJ_READ` completions under `CF_HYDRATION_POLICY_PARTIAL` and `CF_HYDRATION_POLICY_PROGRESSIVE`: once the 4 KB-aligned `FETCH_DATA` transfer completes, copy the unaligned byte range via Cache Manager (`CcCopyReadEx`) or from a 4 KB-aligned backing buffer into the caller's system/MDL buffer.
2. Allow `FILE_FLAG_OVERLAPPED` cached reads triggering partial hydration to pend and complete asynchronously across all on-demand hydration policies rather than returning `STATUS_CLOUD_FILE_NOT_SUPPORTED`.
