# cldflt.sys Error 327: instrumented rerun, 2026-12-31

Raw files in this folder: `environment.txt`, `run-A-console.txt`, `run-A-diag.log`, `run-B-skipped.txt`
(and `environment-attempt1-2026-12-31T1228.txt` from a first attempt that stopped before any run).

## Environment (from `environment.txt`)

| Item | Value |
|---|---|
| `[Environment]::OSVersion` | `Microsoft Windows NT 10.0.26200.0` (registry: CurrentBuild 26200, UBR 10251, DisplayVersion 25H2) |
| `cldflt.sys` | `10.0.26100.10248` |
| `hydrantflt` | not loaded (`fltmc filters` lists no hydrantflt) |
| Microsoft Defender | `AMRunningMode = Not running`, `RealTimeProtectionEnabled = False`; no antivirus minifilter in `fltmc filters` |

Defender real-time protection is off on this machine, so **Run A is a run with no real-time scanner**.
Run B (Defender exclusion) could not run because Defender is not running (`run-B-skipped.txt`).
A Defender-on pass (A2 without exclusion, B with one exclusion) is pending.

## How to read the diagnostics

- `FETCH_DATA` lines are written by the provider **after** `CfExecute` returns, so their timestamps are
  completion times, not callback-entry times.
- Ranges are `CfGetPlaceholderRangeInfo(CF_PLACEHOLDER_RANGE_INFO_ONDISK, 0, fileSize)` in the reader:
  (i) immediately after the second `CreateFileW` returns, (ii) immediately before the test `ReadFile`.
- "reader" below means the reader child process of that cell (`repro_cldflt_327.exe --reader`). Its PID is in
  the `CASE begin` line of `run-A-diag.log`.

## Run A (Defender off, no exclusion): the 73,729-byte cells

Each cell first reads `[28672, 45056)` on one handle, closes it, opens a second handle and reads 6,622 bytes at
the test offset. Every `FETCH_DATA` in all 15 of these cells was requested by the reader process itself;
no other process appears in `run-A-diag.log`.

| Policy | Test read | FETCH_DATA (offset + length, all by the reader) | On disk at (i) | On disk at (ii) | ReadFile |
|---|---|---|---|---|---|
| PARTIAL | sync @42905 | 28672+16384; 45056+4096; 53248+4096 (CfExecute 0x8007018E); 49152+4096 | [28672, 45056) | [28672, 49152) | **327** |
| PARTIAL | &ov @42905 | same four | [28672, 45056) | [28672, 49152) | **327** |
| PARTIAL | ctrl @42904 | same four | [28672, 45056) | [28672, 49152) | OK, 6622 bytes |
| PROGRESSIVE | sync @42905 | same four | [28672, 45056) | [28672, 49152) | **327** |
| PROGRESSIVE | &ov @42905 | same four | [28672, 45056) | [28672, 49152) | **327** |
| PROGRESSIVE | ctrl @42904 | same four | [28672, 45056) | [28672, 49152) | OK, 6622 bytes |
| PARTIAL + STREAMING | sync @42905 | same four | [28672, 45056) | [28672, 49152) | **327** |
| PARTIAL + STREAMING | &ov @42905 | same four | [28672, 45056) | [28672, 49152) | **327** |
| PARTIAL + STREAMING | ctrl @42904 | same four | [28672, 45056) | [28672, 49152) | OK, 6622 bytes |
| PROGRESSIVE + STREAMING | sync @42905 | same four | [28672, 45056) | [28672, 49152) | **327** |
| PROGRESSIVE + STREAMING | &ov @42905 | same four | [28672, 45056) | [28672, 49152) | **327** |
| PROGRESSIVE + STREAMING | ctrl @42904 | same four | [28672, 45056) | [28672, 49152) | OK, 6622 bytes |
| FULL (control) | sync @42905 | 0+73729 | [0, 73729) | [0, 73729) | OK |
| FULL (control) | &ov @42905 | 0+73729 | [0, 73729) | [0, 73729) | OK |
| FULL (control) | ctrl @42904 | 0+73729 | [0, 73729) | [0, 73729) | OK |

Order of the `FETCH_DATA` completions in the on-demand cells, from the timestamps:
`28672+16384` (step 1) is logged just after point (i) (see note below); `45056+4096` completes between
point (i) and point (ii), before `ReadFile` is called; `53248+4096` and `49152+4096` complete after `ReadFile`
returned 327 (the `53248` transfer returns `0x8007018E`, `ERROR_CLOUD_FILE_REQUEST_CANCELED`, after the reader exits).

Note: the provider logs the step-1 `28672+16384` transfer slightly after the reader's step-1 `ReadFile` has already
returned all 16,384 bytes, which fits the completion-time logging above.

## Run A: the other cells

| Policy | Cell | FETCH_DATA (all by the reader) | On disk at (i) | On disk at (ii) | ReadFile |
|---|---|---|---|---|---|
| PARTIAL, PROGRESSIVE, both + STREAMING | async tail @3901, 200 B, 4,097-byte file | 0+4096; 4096+1 | [0, 4096) | [0, 4097) | OK, 196 bytes (EOF) |
| PARTIAL, PARTIAL + STREAMING, PROGRESSIVE + STREAMING | async mid @37391, 250,007-byte file | 0+36864; 36864+4096; 40960+4096 (0x8007018E) | [0, 36864) | [0, 40960) | **379**, with 2921 bytes reported |
| PROGRESSIVE | async mid @37391 | 0+36864; 36864+4096; 40960+4096 | [0, 40960) | [0, 40960) | **379**, with 2921 bytes reported |
| FULL | both | whole file | whole file | whole file | OK |

## What Run A shows (observed only)

1. **No whole-file hydration on open.** At point (i), right after the second `CreateFileW`, the on-disk range is exactly
   the step-1 range `[28672, 45056)` in every on-demand 73,729-byte cell.
2. **No other process requested data.** Every `FETCH_DATA` came from the reader process.
3. **The resident/unhydrated boundary exists at `ReadFile` time, but at 49,152, not 45,056.** Between point (i) and
   point (ii) a `FETCH_DATA` for `[45056, 49152)` is completed for the reader's PID, although the reader issues no read
   in between (it calls `SetFilePointerEx`, allocates its buffer and queries ranges). The log does not show what issued it.
   At `ReadFile` the on-disk range is `[28672, 49152)` and the test read `[42905, 49527)` crosses 49,152 into unhydrated space.
4. **327 still occurs** at 42,905 in all four on-demand policies (sync seek and sync `&overlapped`), while 42,904 passes
   with identical on-disk ranges at both points. FULL passes.
5. Differences from `REPORT.md`: the async tail cell at 3,901 passed in every policy in this run, and the async mid cell
   failed with 379 in all four on-demand policies (it also reported 2,921 bytes read).

Pending: Defender-on pass (A2 and B), then conclusions for the reviewer.
