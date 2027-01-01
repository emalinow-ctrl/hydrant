# The Unofficial `cldflt.sys` Field Guide

*Eight hard-won rules of the Windows Cloud Files Mini-Filter Driver (`cfapi.h` / `cldapi.dll` / `cldflt.sys`), verified against Windows 11 (`10.0.26100+`) and the Windows SDK C++ headers.*

Microsoft's `CloudMirror` C++/WinRT sample demonstrates basic whole-file hydration, so several sharp edges of `cldflt.sys` only appear when you build an asynchronous, concurrent, byte-range sync provider and torture it with real `FILE_FLAG_OVERLAPPED` + `CancelIoEx` readers.

Every rule below was uncovered or verified while building [Hydrant](https://github.com/emalinow-ctrl/hydrant).

---

## Trap 1: `CF_OPERATION_PARAMETERS.ParamSize` Is `40`, Not `sizeof(CF_OPERATION_PARAMETERS)` (`48`)

`CF_OPERATION_PARAMETERS` is a union whose largest arm (`RetrieveData` / `AckRename` / `TransferPlaceholders`) makes `sizeof(CF_OPERATION_PARAMETERS) == 48` on 64-bit Windows.

If you set `opParams.ParamSize = (uint)sizeof(CF_OPERATION_PARAMETERS)` for `CF_OPERATION_TYPE_TRANSFER_DATA`, **`CfExecute` rejects every transfer with `0x8007017C` (`ERROR_CLOUD_FILE_INVALID_REQUEST`)**.

`<cfapi.h>` defines a macro that computes the exact end of the active union arm:

```c
#define CF_SIZE_OF_OP_PARAM(field) \
    (offsetof(CF_OPERATION_PARAMETERS, field) + sizeof(((CF_OPERATION_PARAMETERS*)0)->field))
```

| Operation (`x64` / `arm64`) | `offsetof` | Arm `sizeof` | Required `ParamSize` | Union `sizeof` |
|---|---:|---:|---:|---:|
| `TransferData` | `8` | `32` | **`40`** | `48` |
| `AckData` | `8` | `24` | **`32`** | `48` |
| `AckDehydrate` | `8` | `24` | **`32`** | `48` |

**Defense:** Compile a tiny C++ probe (`tests/abi-check/abi_check.cpp`) against the real Windows SDK `<cfapi.h>` in CI and diff its output byte-for-byte against your managed structs.

---

## Trap 2: The 4 KB + EOF Alignment Rule Applies to **Failed** Transfers Too

Most providers align successful `TRANSFER_DATA` calls to 4 KB boundaries. Fewer realize **`cldflt.sys` enforces the exact same alignment check when `CompletionStatus != STATUS_SUCCESS`**:

1. `Offset % 4096 == 0` — always.
2. `Length % 4096 == 0` — **unless** `Offset + Length >= FileSize` (EOF), where exact remaining byte length is required/permitted.
3. If `FileSize == 0`, `Offset == 0` and `Length == 0`.

If a mid-file network read fails and you call `CfExecute(TRANSFER_DATA, CompletionStatus = STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE)` with the raw user `Offset` or unaligned `Length`, `CfExecute` itself fails with `0x8007017C` (`ERROR_CLOUD_FILE_INVALID_REQUEST`) — leaving the user's `ReadFile` IRP hanging until the 60-second kernel timeout (`Win32 426`, `ERROR_CLOUD_FILE_REQUEST_TIMEOUT`).

---

## Trap 3: Non-`STATUS_CLOUD_FILE_*` Failure Codes Are Silently Flattened

When failing a `TRANSFER_DATA` operation, `CompletionStatus` is an `NTSTATUS`, **not** an `HRESULT` or Win32 error code — and `cldflt.sys` only preserves codes inside the `STATUS_CLOUD_FILE_*` range (`0xC000CF00..0xC000CFFF`, defined in `<ntstatus.h>`):

| `NTSTATUS` | Hex | Win32 Error Seen by Caller |
|---|---|---:|
| `STATUS_CLOUD_FILE_NETWORK_UNAVAILABLE` | `0xC000CF11` | `388` (`ERROR_CLOUD_FILE_NETWORK_UNAVAILABLE`) |
| `STATUS_CLOUD_FILE_ACCESS_DENIED` | `0xC000CF18` | `395` (`ERROR_CLOUD_FILE_ACCESS_DENIED`) |
| `STATUS_CLOUD_FILE_REQUEST_CANCELED` | `0xC000CF1B` | `398` (`ERROR_CLOUD_FILE_REQUEST_CANCELED`) |
| `STATUS_CLOUD_FILE_REQUEST_TIMEOUT` | `0xC000CF1F` | `426` (`ERROR_CLOUD_FILE_REQUEST_TIMEOUT`) |
| `STATUS_CLOUD_FILE_NOT_IN_SYNC` | `0xC000CF08` | `377` (`ERROR_CLOUD_FILE_NOT_IN_SYNC`) |

Passing generic NTSTATUS codes like `STATUS_ACCESS_DENIED` (`0xC0000022`) or an `HRESULT` like `0x80070005` causes `cldflt.sys` to flatten the status to `STATUS_CLOUD_FILE_UNSUCCESSFUL` (`0xC000CF12`).

---

## Trap 4: `CF_CALLBACK_INFO.CorrelationVector` Is Stack/Callback-Scoped (`0xC0000005`)

In `CF_CALLBACK_TYPE_FETCH_DATA`, `info->CorrelationVector` points to a `CORRELATION_VECTOR` buffer owned by the callback dispatcher in `cldapi.dll`.

If your callback queues work onto a thread pool / `Channel<T>` and returns immediately (as any non-blocking provider should), **`info->CorrelationVector` becomes a dangling pointer the instant the callback returns**. Passing that saved pointer into `CfExecute(&opInfo, &opParams)` from a worker thread crashes the provider process with `0xC0000005` (`STATUS_ACCESS_VIOLATION`).

**Defense:** Either copy the `CORRELATION_VECTOR` struct by value into pinned worker-owned memory, or set `opInfo.CorrelationVector = null` (the field is optional).

---

## Trap 5: `CF_CALLBACK_INFO.RequestKey` Is `0` on `FETCH_DATA` and `CANCEL_FETCH_DATA`

`CF_CALLBACK_INFO` contains both `TransferKey` (per open kernel stream/hydration context) and `RequestKey`. You might expect each concurrent reader's `FETCH_DATA` to carry a distinct non-zero `RequestKey` and its `CANCEL_FETCH_DATA` to carry the matching `RequestKey`.

On real Windows 11 `cldflt.sys`, **`RequestKey` is `0` on both `FETCH_DATA` and `CANCEL_FETCH_DATA`**:

```text
[00:09:01.161] FETCH  t-10-262147b.dat req=[0..+262147] (RequestKey=0)
[00:09:01.162] FETCH  t-10-262147b.dat req=[0..+262147] (RequestKey=0)
[00:09:01.163] CANCEL t-10-262147b.dat req=[0..+266240] (RequestKey=0)
```

If you store active demand per file as a flat boolean union (`IntervalSet`) and subtract `CANCEL_FETCH_DATA` directly:
1. Reader 1 and Reader 2 both request `[0..262147]`.
2. Reader 1 calls `CancelIoEx`. `cldflt.sys` sends **one** `CANCEL_FETCH_DATA` for `[0..266240]`.
3. A boolean interval set drops `[0..262147]` completely and aborts the store read — **starving Reader 2 for 60 seconds until `ERROR_CLOUD_FILE_REQUEST_TIMEOUT` (`426`)**.

**Defense:** Reference-count demanded byte intervals per `TransferKey` (`DemandCounter` in `HydrationCoordinator.cs`):
- Each `FETCH_DATA` increments `[alignedStart, alignedEnd)` by `+1`.
- Each `CANCEL_FETCH_DATA` snaps inward to 4 KB boundaries (`SnapCancelInward`) and decrements by `-1`, abandoning only sub-ranges whose count reaches `0`.
- Completing or failing a slice clears its count on that transferred range (one successful `CfExecute(TRANSFER_DATA)` satisfies all waiting readers on that range).

---

## Trap 6: `TransferKey` Reuse Across Different Files + Per-File Transfer Ordering

Two subtle data-corruption traps appear under high file churn:

1. **`TransferKey` reuse:** Once all handles/transfers for File A close, `cldflt.sys` can assign the exact same `TransferKey` value to File B — without necessarily delivering a `CANCEL_FETCH_DATA` if File A's read-ahead ended simultaneously. Always decode `CF_CALLBACK_INFO.FileIdentity` on every callback; if the file identity attached to `TransferKey` changes, retire the old state and cancel any in-flight reads before accepting demand for the new file.
2. **Out-of-order parallel chunk transfers on one file:** Calling `CfExecute(TRANSFER_DATA)` concurrently from multiple worker threads on non-contiguous chunks of the *same* `TransferKey` can leave zero-filled 4 KB pages marked hydrated under racing cancels/dehydrations. Serialize workers *per file* (`WorkerOwned = true`, transferring chunks in ascending file offset order) while keeping workers parallel *across files*.

---

## Trap 7: `CF_HYDRATION_POLICY_PARTIAL` and Unaligned Reads (`Win32 327` & `379`)

`CF_HYDRATION_POLICY_PARTIAL` tells `cldflt.sys` to hydrate only requested ranges without background-hydrating the rest of the file (unlike `CF_HYDRATION_POLICY_PROGRESSIVE`).

On Windows 11, `cldflt.sys` has a sharp kernel quirk when a placeholder is **partially hydrated** (sparse holes + hydrated ranges on disk):

- **Minimal deterministic repro:**
  1. Register a sync root with `CF_HYDRATION_POLICY_PARTIAL`.
  2. Create a `73,729`-byte placeholder.
  3. Open and read `[28672..+16384]` (4 KB-aligned). `CfExecute(TRANSFER_DATA)` returns `S_OK`; `fsutil sparse queryrange` shows `[0x7000..+0x4000]` allocated on disk.
  4. Open the file again (even synchronously via `FileStream.OpenRead`) and read `6,622` bytes at offset **`42,905`** (`42905 % 4 == 1`, crossing the `45,056` boundary into unhydrated space).
  5. `cldflt.sys` sends `FETCH_DATA [45056..+8192]`, your provider calls `CfExecute(TRANSFER_DATA)` which returns **`S_OK`**, and **`ReadFile` still fails in the caller with Win32 error `327` (`ERROR_OFFSET_ALIGNMENT_VIOLATION` / `STATUS_INVALID_OFFSET_ALIGNMENT`)**! Reading at `42,904` (`% 4 == 0`) or `45,056` (`% 4096 == 0`) succeeds.
  6. Similarly, overlapped (`FILE_FLAG_OVERLAPPED`) unaligned reads on partially-hydrated files whose logical size is not a multiple of 4 KB (e.g., `4,097` bytes) can fail in the caller with Win32 error `379` (`ERROR_CLOUD_FILE_NOT_SUPPORTED`).

**Standalone C++ (`repro_cldflt_327.cpp`) Windows 11 (`10.0.26200`) policy matrix (back-to-back straddling reads while `[28,672..45,056)` is resident):**

| Policy & Modifier | Back-to-back odd `@42905` (`%4==1`) | Control `@42904` (`%4==0`) | With `drivers/hydrantflt` (`370050`) |
|---|---|---|---|
| `PARTIAL` | FAIL (`Win32 327`, `CfExec=S_OK`) | PASS | **PASS (byte-exact)** |
| `PROGRESSIVE` | FAIL (`Win32 327`, `CfExec=S_OK`) | PASS | **PASS (byte-exact)** |
| `PARTIAL` + `STREAMING_ALLOWED` | FAIL while resident (`Win32 327`); PASS once evicted (`OnDiskData=0`) | PASS | **PASS (byte-exact)** |
| `PROGRESSIVE` + `STREAMING_ALLOWED` | FAIL while resident (`Win32 327`); PASS once evicted (`OnDiskData=0`) | PASS | **PASS (byte-exact)** |
| `FULL` | PASS (byte-exact) | PASS | **PASS (byte-exact)** |

This proves error `327` is a **`cldflt.sys` kernel bug** in Windows' split-read completion path whenever an `offset % 4 != 0` cached read straddles a resident 4 KB page into a newly-hydrated 4 KB page (see [`repros/msft-cldflt-327/`](../repros/msft-cldflt-327/)).

**Root-cause mechanism (confirmed via OSR kernel filesystem analysis):**
1. Data is hydrated cleanly into the placeholder (`CfExecute(TRANSFER_DATA)` returns `S_OK`).
2. `cldflt.sys` builds a partial MDL describing the application's buffer range that needs to be read in and sends that MDL as a non-cached paging read down to NTFS.
3. NTFS sees a non-sector-aligned non-cached I/O and checks the request against the underlying adapter's alignment requirement:
   ```c
   (BufferVA - (Offset % SectorSize)) & AlignmentRequirement != 0
   ```
4. Because `cldflt.sys` did not satisfy the alignment requirement when issuing the non-cached I/O, NTFS rightly rejects it with `STATUS_INVALID_OFFSET_ALIGNMENT` (Win32 error `327`).

**Microsoft Q&A #6114488 findings (Windows 11 `26200` vs `26300.9457`):**
- Official Microsoft documentation confirms there is **no** 4-byte offset alignment requirement for ordinary cached `ReadFile` calls (`FILE_FLAG_NO_BUFFERING` sector-alignment rules do not apply, and `CF_OPERATION_PARAMETERS` 4 KB alignment applies only to the provider's `TRANSFER_DATA` call).
- Although the `CF_HYDRATION_POLICY_PRIMARY` docs note that `CF_HYDRATION_POLICY_PARTIAL` is *"not currently supported"*, the same Error `327` failure reproduces under `CF_HYDRATION_POLICY_PROGRESSIVE` on build `26200`.
- On **Windows 11 Pro x64 build `26300.9457` (`cldflt.sys 10.0.26100.9444`)**, testing the same `73,729`-byte repro observed the entire file hydrating during the initial `CreateFileW` call (even when `[28672, 45056)` was pre-hydrated via `CfHydratePlaceholder`), leaving no partial hydration boundary at `ReadFile` time and allowing all 20/20 reads (`42905` and `42904`) to pass. When reproducing on newer builds, check `CfGetPlaceholderRangeInfo` right after `CreateFileW` to verify whether Defender/AV or `cldflt.sys` already hydrated the whole file before `ReadFile`.
- **Instrumented rerun on build `26200.10251` (`cldflt.sys 10.0.26100.10248`, 2026-12-31):** with Microsoft Defender real-time scanning and no exclusion, each on-demand placeholder received one whole-file `FETCH_DATA` during its first open/read, so `CfGetPlaceholderRangeInfo(ONDISK)` showed the whole file on disk after `CreateFileW` and every read passed. With Defender off, or with a Defender path exclusion on the sync root, the boundary survived to `ReadFile` and `ReadFile(42905, 6622)` failed with `327` under all four on-demand policies while `42904` passed. `cldflt.sys` attributed every `FETCH_DATA`, including the whole-file ones, to the reading process, not to `MsMpEng.exe`. To reproduce, exclude the sync root from real-time scanning (or test with no on-access scanner). Logs: [`repros/msft-cldflt-327/results-2026-12-31/`](../repros/msft-cldflt-327/results-2026-12-31/SUMMARY.md).

Because `STREAMING_ALLOWED` commits `0` bytes to NTFS sparse extents, it avoids permanent on-disk sparse boundaries across cache evictions, whereas persistent `PARTIAL`/`PROGRESSIVE` leaves permanent boundaries on disk.

**GitHub Windows runner (`windows-latest`), `scripts/odd-offset-check.ps1`, Dec 31 2026:**

The same reads, plus 200 random odd offsets read cold and then warm (sync and overlapped), byte-compared against the source:

| Policy | Win32 `327` / `379` | Wrong bytes (zeros) | Byte-exact odd200 | First 64 KB at the middle of 1 GiB |
|---|---|---|---|---|
| `partial` | 17–21 / 9–13 | 265–286 reads | 37–46 / 200 | ~12 ms |
| `progressive` | 19–20 / 10–13 | 267+ reads | 37–45 / 200 | ~15 ms |
| `partial` + `STREAMING_ALLOWED` | 0 / 0 | 0 | 200 / 200 | ~9 ms |
| `full` (with or without `STREAMING_ALLOWED`) | 0 / 0 | 0 | 200 / 200 | ~8–12 s |

The wrong-byte reads return the right length with zeros where data should be, so a caller gets no error at all. That makes the on-demand policies unsafe for arbitrary readers, not just noisy. `STREAMING_ALLOWED` passed on the runner, but the Windows 11 `26200` matrix above shows it failing while pages are resident, so Hydrant doesn't rely on it.

**What Hydrant does:**
- `--policy auto` (the default) registers `CF_HYDRATION_POLICY_PARTIAL` only while the `hydrantflt` service is running, and `CF_HYDRATION_POLICY_FULL` otherwise. The mount prints which one it picked and why.
- An explicit `--policy partial` or `--policy progressive` is honoured, with a warning when `hydrantflt.sys` isn't running. Use it when your consumers read 4-byte / 4 KB aligned blocks (media scrubbers, `mmap` / page-fault readers, archive and tensor chunk loaders) and you want on-demand ranges.
- Load Hydrant's experimental [`drivers/hydrantflt`](../drivers/hydrantflt/) minifilter (altitude `370050` above `CldFlt` `180451`) for persistent `CF_HYDRATION_POLICY_PARTIAL` *and* arbitrary odd-offset sync/overlapped `ReadFile` support. It is test-signed only, so it needs test signing on the machine; that is why it can't be the default for everyone yet.

---

## Trap 8: `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` Changes `CfExecute` Cost by 6×

By default (`CF_HYDRATION_POLICY_MODIFIER_NONE`), every `CfExecute(TRANSFER_DATA)` call commits hydrated bytes into NTFS sparse extents and updates the placeholder's on-disk hydration bitmap. On Windows 11 (`10.0.26200`, NVMe SSD), that synchronous NTFS write costs **~1.20 ms per `CfExecute`** and caps repeated warm 64 KB random reads at ~145 MB/s.

Adding `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` (`hydrant mount-http --streaming`) allows `cldflt.sys` to satisfy reads directly into the Windows Cache Manager without writing hydrated extents to NTFS:

| Metric (2 GB file, Windows 11) | Persistent NTFS (default) | `STREAMING_ALLOWED` (`--streaming`) |
|---|---:|---:|
| `CfExecute(TRANSFER_DATA)` P50 | `1.18–1.20 ms` | **`0.19 ms` (6.2× faster)** |
| Cold 64 KB random reads | `29.6 MB/s` | **`91.3 MB/s` (3.1× faster)** |
| Warm 64 KB random reads | `145.7 MB/s` | **`1,354.2 MB/s` (9.3× faster)** |
| Sequential 256 MB read | `375.9 MB/s` | **`699.4 MB/s` (1.9× faster)** |
| On-disk NTFS space used | `267 MB` (persists across reboot) | **`0 MB`** (RAM cache only) |

**Trade-off:** Use `STREAMING_ALLOWED` for read-only streaming, media, ML dataset loading, and analytics where zero disk footprint and maximum read speed matter. Omit it when you want hydrated byte ranges to persist on NTFS across cache eviction and remounts (inspectable with `CfGetPlaceholderRangeInfo` / `hydrant status <path> --ranges`).

**With Microsoft Defender scanning the folder:** an open that passes `SECURITY_SQOS_PRESENT` (every .NET `FileStream` does) waits for the 60 s timeout, even though every `CfExecute` returned `S_OK`. Holding a second handle on the file (`FILE_READ_ATTRIBUTES` is enough) during `CfExecute` lets the open finish. It also makes `cldflt.sys` write the data to disk, so do it only when a scan is likely. See [the measurements](../BENCHMARKS.md#the---streaming-stall-and-its-fix).

---

## Trap 9: A Request Outlives Its Last Reader, but Your Answer Doesn't (`0x8007018E`, then `426` Forever)

`CfExecute(TRANSFER_DATA)` only works while some handle on the file is open. If the last reader closes first, it returns `0x8007018E` (request canceled). That looks harmless, but `cldflt.sys` can still count the `FETCH_DATA` as pending, and it does not always send a `CANCEL_FETCH_DATA` to say otherwise.

On Windows 11 (`10.0.26200`) with `CF_HYDRATION_POLICY_FULL`, TransferKey and RequestKey are the same throughout:

```text
.722313 FETCH  0+73729          reader 1
.726376 TRANSFER_DATA begins
.726842 FETCH  0+73729          reader 2 arrives while that transfer is finishing
.730419 TRANSFER_DATA = S_OK    file is hydrated; no handle is left open by the next line
.736317 TRANSFER_DATA = 8007018E   the answer to the second FETCH; no CANCEL was sent
        ... file is dehydrated ...
        every read now joins the lost request: no FETCH_DATA arrives, each read fails with Win32 426 after 60 s
```

No reader has to cancel anything for this to happen. Skipping the second transfer does not help either: the request is left pending all the same.

**Defense:** When a transfer (or a failure status) is rejected as canceled, open the file yourself with `FILE_READ_ATTRIBUTES` and send the same answer again under the same TransferKey while you hold the handle (`TransferOrReopen` in `HydrationCoordinator.cs`). Open it by `CF_CALLBACK_INFO.FileId`, since the path may have changed. Bytes written locally in the meantime are kept: `cldflt.sys` accepts the late transfer without overwriting them.
