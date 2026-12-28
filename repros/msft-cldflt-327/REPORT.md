# `cldflt.sys` Partial-Hydration Unaligned Read Defects (`ERROR_OFFSET_ALIGNMENT_VIOLATION` / `327` & `ERROR_CLOUD_FILE_NOT_SUPPORTED` / `379`)

*Ready-to-file report for Windows Feedback Hub (`Developer Platform → API Feedback`) and OSR `ntfsd`.*

## Summary

On Windows 11 (`10.0.26200`), when a Cloud Files sync root is registered with **`CF_HYDRATION_POLICY_PARTIAL`** or **`CF_HYDRATION_POLICY_PROGRESSIVE`** without `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED`, `cldflt.sys` fails ordinary cached user-mode `ReadFile` calls that cross from an already-hydrated NTFS sparse extent into an unhydrated range:

1. **Synchronous odd-offset `ReadFile` fails with Win32 Error `327` (`ERROR_OFFSET_ALIGNMENT_VIOLATION` / `STATUS_INVALID_OFFSET_ALIGNMENT`, `0xC00002E3`)** — *after* `cldflt.sys` invokes `CF_CALLBACK_TYPE_FETCH_DATA` and *after* the provider's `CfExecute(CF_OPERATION_TYPE_TRANSFER_DATA)` returns **`S_OK`** (`0x00000000`). Reading 1 byte earlier at a 4-byte-aligned offset (`42,904` vs `42,905`) succeeds.
2. **Overlapped (`FILE_FLAG_OVERLAPPED`) unaligned `ReadFile` fails with Win32 Error `327` or Win32 Error `379` (`ERROR_CLOUD_FILE_NOT_SUPPORTED` / `STATUS_CLOUD_FILE_NOT_SUPPORTED`, `0xC000CF0B`)** when crossing into unhydrated space on partially-hydrated files.

Enabling **`CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED`** on the exact same `PARTIAL` or `PROGRESSIVE` sync root makes every single case **pass byte-for-byte**.

---

## Standalone Zero-Dependency C++ Reproduction

[`repro_cldflt_327.cpp`](repro_cldflt_327.cpp) uses only `<windows.h>`, `<cfapi.h>`, and `cldapi.lib` (no third-party libraries or managed runtimes):

```cmd
cl.exe /nologo /W4 /WX /EHsc /O2 repro_cldflt_327.cpp /link cldapi.lib
repro_cldflt_327.exe
```

### Minimal Steps Inside `repro_cldflt_327.cpp` (Defect 1 — Error `327`)

1. Register a sync root on NTFS with `CF_HYDRATION_POLICY_PARTIAL` and `CF_HYDRATION_POLICY_MODIFIER_NONE`.
2. Create a `73,729`-byte placeholder (`CF_PLACEHOLDER_CREATE_FLAG_MARK_IN_SYNC`).
3. Open with `CreateFileW(..., FILE_ATTRIBUTE_NORMAL)` (ordinary cached synchronous I/O — **not** `FILE_FLAG_NO_BUFFERING`) and read `16,384` bytes at offset `28,672` (`0x7000..0xB000`). `CfExecute(TRANSFER_DATA)` transfers `[28,672..45,056)` and returns `S_OK`. Close handle.
4. Open a fresh cached synchronous handle and read `6,622` bytes at odd offset **`42,905`** (`42,905 % 4 == 1`, straddling the `45,056` hydrated-to-unhydrated boundary).
5. `cldflt.sys` dispatches `CF_CALLBACK_TYPE_FETCH_DATA` for `[45,056..53,248)`. The callback transfers `[45,056..53,248)` (4 KB-aligned) via `CfExecute(TRANSFER_DATA)` which returns **`S_OK` (`0x00000000`)**.
6. **`ReadFile` still fails in the caller with `GetLastError() == 327` (`ERROR_OFFSET_ALIGNMENT_VIOLATION`).**
7. Repeating the exact same sequence at offset **`42,904`** (`% 4 == 0`) or **`45,056`** (`% 4096 == 0`) returns `TRUE` and exact bytes.

### Observed Matrix on Windows 11 Pro `10.0.26200` (Stock `cldflt.sys`, No Upper Alignment Filter)

| Hydration Policy | Sync Odd `@42905` (`%4==1`) | Control `@42904` (`%4==0`) | Overlapped Tail `@3901` (`4,097 B`) | Overlapped Mid `@37391` (`250,007 B`) |
|---|---|---|---|---|
| `PARTIAL` (persistent) | **FAIL `Win32=327` (`CfExec=0x00000000`)** | PASS | **FAIL `Win32=327`** | **FAIL `Win32=327` / `379`** |
| `PROGRESSIVE` (persistent) | **FAIL `Win32=327` (`CfExec=0x00000000`)** | PASS | **FAIL `Win32=327`** | **FAIL `Win32=327` / `379`** |
| **`PARTIAL + STREAMING_ALLOWED`** | **PASS (`CfExec=0x00000000`)** | **PASS** | **PASS** | **PASS** |
| **`PROGRESSIVE + STREAMING_ALLOWED`** | **PASS (`CfExec=0x00000000`)** | **PASS** | **PASS** | **PASS** |
| `FULL` (control) | PASS (`CfExec=0x00000000`) | PASS | PASS | PASS |

---

## Root-Cause Analysis & Proposed Fix Inside `cldflt.sys`

### Proven Facts
1. The provider's `CfExecute(CF_OPERATION_TYPE_TRANSFER_DATA)` call succeeds (`S_OK`) with 4 KB-aligned `Offset` and `Length` (clamped to `FileSize` at EOF).
2. The failure occurs **only** when `cldflt.sys` persists hydrated ranges as NTFS sparse extents (`MODIFIER_NONE`) and a single cached `IRP_MJ_READ` spans a hydrated extent and a newly-hydrated extent at a non-4-byte-aligned offset (or uses `FILE_FLAG_OVERLAPPED`).
3. Attaching a small Filter Manager minifilter ([`drivers/hydrantflt/hydrantflt.c`](../../drivers/hydrantflt/hydrantflt.c)) above `CldFlt` (`370050 > 180451`) that converts unaligned cached `IRP_MJ_READ` requests into 4 KB-aligned (EOF-clamped) synchronous `FltReadFile` calls and copies the sub-page slice `[reqOffset - alignedStart .. +copyLen)` into the caller's locked MDL eliminates 100% of `327` and `379` errors across 200/200 randomized odd-offset sync and overlapped reads.

### Inferred Root Cause Inside `cldflt.sys` (Hypothesis)
When `STREAMING_ALLOWED` is absent, `cldflt.sys`'s post-hydration read completion / NTFS sparse-extent stitching path enforces an alignment check (`STATUS_INVALID_OFFSET_ALIGNMENT`) on the caller's original `Parameters.Read.ByteOffset` (an alignment constraint appropriate only for `IRP_NOCACHE` / `IRP_PAGING_IO`, not cached `ReadFile`), and rejects certain `FILE_FLAG_OVERLAPPED` (`!FO_SYNCHRONOUS_IO`) hydration reads with `STATUS_CLOUD_FILE_NOT_SUPPORTED`.

### Proposed Fix in `cldflt.sys`
1. For cached (`!(IrpFlags & (IRP_NOCACHE | IRP_PAGING_IO))`) `IRP_MJ_READ` requests on `PARTIAL` and `PROGRESSIVE` placeholders, once the 4 KB-aligned backing hydration transfer succeeds, satisfy the caller's arbitrary byte-offset read via Cache Manager (`CcCopyReadEx`) or copy the unaligned sub-slice from the 4 KB-aligned backing read into the caller's MDL/system buffer without requiring 4-byte or sector alignment on `ByteOffset`.
2. Support asynchronous completion (`STATUS_PENDING`) for `FILE_FLAG_OVERLAPPED` cached reads triggering partial hydration rather than failing with `STATUS_CLOUD_FILE_NOT_SUPPORTED`.

---

## Attaching a WPR Kernel Trace (`Microsoft-Windows-CloudFiles-Filter`)

Run from an elevated PowerShell 7 prompt:

```powershell
.\repros\msft-cldflt-327\capture-trace.ps1
```

This records `Microsoft-Windows-CloudFiles-Filter` (`{4580BB06-BAED-5B62-A4D5-92FA7156E7DB}`), `Microsoft-Windows-FilterManager` (`{F3C5E28E-63F6-49C7-A204-E48A1BC4B09D}`), and kernel `FileIO` stacks around `repro_cldflt_327.exe` into `bin\cldflt_error327_win11.etl`.
