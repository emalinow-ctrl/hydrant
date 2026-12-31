# cldflt.sys Error 327: instrumented rerun, 2026-12-31

Machine: Windows 11 build 26200 (UBR 10251, 25H2), `cldflt.sys` 10.0.26100.10248, `hydrantflt` not loaded.
Source: `repro_cldflt_327.cpp` and `build.ps1` at commit `ae3eda0`, unchanged for all three runs (the binary was rebuilt before each run).

| Run | Defender | Exclusion on test folder | Raw files |
|---|---|---|---|
| A | not running (`AMRunningMode = Not running`, no WdFilter in `fltmc filters`) | n/a | `run-A-console.txt`, `run-A-diag.log`, `environment-2026-12-31T123115.txt` |
| A2 | scanning (`Normal`, real-time on, WdFilter loaded at altitude 328010) | none | `run-A2-console.txt`, `run-A2-diag.log`, `environment.txt` |
| B | scanning (same as A2) | `Add-MpPreference -ExclusionPath %TEMP%\cldflt327-test`, present before B and removed after (`run-B-exclusion.txt`) | `run-B-console.txt`, `run-B-diag.log`, `environment.txt` |

The user turned Defender on between A and A2. `run-B-skipped.txt` records why B was skipped in the Run A pass and in an
attempt in between; `defender-toggle.txt` and `environment-2026-12-31T123548.txt` are from that attempt, in which the
script found Defender blocked by policy and changed nothing. `environment-attempt1-2026-12-31T1228.txt` is from a first attempt that stopped before any run.

## How to read the diagnostics

- `FETCH_DATA` lines are written by the provider **after** `CfExecute` returns, so their timestamps are completion
  times, not callback-entry times, and can trail the reader by a few hundred microseconds.
- Ranges are `CfGetPlaceholderRangeInfo(CF_PLACEHOLDER_RANGE_INFO_ONDISK, 0, fileSize)` in the reader:
  (i) immediately after the second `CreateFileW` returns, (ii) immediately before the test `ReadFile`.
- In all three logs every `FETCH_DATA` carries the PID and image of that cell's reader child
  (`\Device\HarddiskVolume3\...\bin\repro_cldflt_327.exe`). No other process appears in any log.

## 73,729-byte cells (sync seek @42905, sync `&ov` @42905, control @42904)

Every cell first reads `[28672, 45056)` on one handle, closes it, then opens a second handle and reads 6,622 bytes.

| Run | Policy | FETCH_DATA (offset+length; all by the reader) | On disk at (i) | On disk at (ii) | @42905 sync / `&ov` | @42904 |
|---|---|---|---|---|---|---|
| A | PARTIAL | 28672+16384; 45056+4096; 53248+4096 (cancelled); 49152+4096 | [28672, 45056) | [28672, 49152) | 327 / 327 | OK |
| A | PROGRESSIVE | same | [28672, 45056) | [28672, 49152) | 327 / 327 | OK |
| A | PARTIAL + STREAMING | same | [28672, 45056) | [28672, 49152) | 327 / 327 | OK |
| A | PROGRESSIVE + STREAMING | same | [28672, 45056) | [28672, 49152) | 327 / 327 | OK |
| A | FULL | 0+73729 | [0, 73729) | [0, 73729) | OK / OK | OK |
| A2 | PARTIAL | **0+73729** (one callback, during step 1) | **[0, 73729)** | [0, 73729) | OK / OK | OK |
| A2 | PROGRESSIVE | 0+73729 | [0, 73729) | [0, 73729) | OK / OK | OK |
| A2 | PARTIAL + STREAMING | 0+73729 | [0, 73729) | [0, 73729) | OK / OK | OK |
| A2 | PROGRESSIVE + STREAMING | 0+73729 | [0, 73729) | [0, 73729) | OK / OK | OK |
| A2 | FULL | 0+73729 | [0, 73729) | [0, 73729) | OK / OK | OK |
| B | PARTIAL | 45056+4096 (cancelled); 28672+16384; 53248+4096 (cancelled); 45056+8192 | [28672, 45056) | **[28672, 45056)** | 327 / 327 | OK |
| B | PROGRESSIVE | same (control cell differs: 28672+16384; 45056+4096; 53248+4096 cancelled; 49152+4096, with [28672, 49152) at both points) | [28672, 45056) | [28672, 45056) | 327 / 327 | OK |
| B | PARTIAL + STREAMING | same as PARTIAL | [28672, 45056) | [28672, 45056) | 327 / 327 | OK |
| B | PROGRESSIVE + STREAMING | same as PARTIAL | [28672, 45056) | [28672, 45056) | 327 / 327 | OK |
| B | FULL | 0+73729 | [0, 73729) | [0, 73729) | OK / OK | OK |

"Cancelled" means `CfExecute` returned `0x8007018E` (`ERROR_CLOUD_FILE_REQUEST_CANCELED`). The fetch list and ranges
are the same for every cell of a row unless noted.

In A and B, the transfers for the bytes after the boundary that the failing read needed (`49152+4096` in A,
`45056+8192` in B) are logged after `ReadFile` had already returned 327. Because the log line is written after
`CfExecute` returns, these logs do not establish whether `CfExecute` finished before or after the caller saw 327.

## Overlapped cells (4,097-byte tail @3901 and 250,007-byte mid @37391)

| Run | Policies | Tail @3901: on disk (i) → (ii), result | Mid @37391: on disk (i) → (ii), result |
|---|---|---|---|
| A | all four on-demand | [0, 4096) → [0, 4097), OK (196 bytes, EOF) | [0, 36864) → [0, 40960), **379** with 2,921 bytes reported (PROGRESSIVE: [0, 40960) at both points, 379) |
| A2 | all four on-demand | [0, 4097) at both points, OK | [0, 250007) at both points, OK |
| B | all four on-demand | [0, 4096) at both points, **327** | [0, 36864) at both points, OK (2,921 bytes) |
| all | FULL | whole file, OK | whole file, OK |

## Step 5 decision (from the data only)

Both statements hold on this machine, under different conditions:

1. **Defender scanning with no exclusion (A2) hydrates the whole file before the boundary can form.** In every
   on-demand row of A2 there is exactly one `FETCH_DATA` per file, for the whole file (`[0, 73729)`, and likewise
   for the 4,097- and 250,007-byte files). It completes during step 1, before the reader's first 16,384-byte
   `ReadFile` returns, so the whole file is on disk at point (i) and every read passes. `cldflt.sys` reports the
   reader process (`repro_cldflt_327.exe`) as the requester, not `MsMpEng.exe`, so these logs cannot name a separate
   process. What they do show: the whole-file request appears only when Defender is scanning the folder (A2), not
   when Defender is off (A) or the folder is excluded (B).
2. **With no scanner reading the file (A, and B with the exclusion), a resident/unhydrated boundary survives to
   `ReadFile` and 327 occurs.** In B the on-disk range at point (ii) is exactly `[28672, 45056)` in all eight
   odd-offset cells, and `ReadFile(42905, 6622)` fails with 327 while `ReadFile(42904, 6622)` passes. In A the
   boundary at `ReadFile` time is at 49,152 (a `45056+4096` fetch for the reader's PID completes between points (i)
   and (ii); the log does not show what issued it), and 327 occurs the same way. Only the reader process requested
   data in either run.

The reviewer's machine (build 26300.9457, `cldflt.sys` 10.0.26100.9444) hydrated the whole file during `CreateFileW`.
That matches A2 on this machine. Her Defender state is not known, so whether Defender explains her result is untested.

## Differences from the earlier `REPORT.md` matrix

- The async tail @3901 cell passed in A and A2 and failed with 327 in B; the async mid @37391 cell failed with 379 in
  A (all four on-demand policies) and passed in B. These two cells vary between runs on the same machine.
- `REPORT.md` step 5 describes `FETCH_DATA [45056..+8192]`; that exact transfer appears in B, while A shows two 4 KB
  transfers (`45056+4096` before the read, `49152+4096` after it).
