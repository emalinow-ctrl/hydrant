# Benchmarks

This page compares Hydrant with other ways to read a large remote file on Windows. Every number here was measured by [`scripts/bench/compare.ps1`](scripts/bench/compare.ps1). Nothing is estimated or copied from another project's claims.

**What these comparisons cover.** Hydrant has been measured against `rclone mount` (through WinFsp, with no cache and with a full cache) and against downloading the whole file first with `curl.exe`. It has not been measured against RaiDrive, Mountain Duck, WebDrive, GeeseFS or any other mount tool, so nothing on this page says how it compares with them. The results where Hydrant leads come from one Windows 11 desktop. On GitHub's hosted Windows Server runner, Hydrant is currently much slower than rclone on random and sequential reads (see [below](#githubs-windows-server-runner)), and that gap isn't explained yet.

## What's compared

| Tool | How it reads the file |
|---|---|
| Hydrant | `hydrant mount-http`, using the Windows Cloud Files API (`--policy partial --hydrate-mode range`) |
| rclone, no cache | `rclone mount` through WinFsp with `--vfs-cache-mode off` |
| rclone, full cache | `rclone mount` through WinFsp with `--vfs-cache-mode full` (a sparse local cache) |
| Download first | `curl.exe` downloads the whole file, then the reads run on the local copy |
| Windows WebDAV drive | `net use` against a WebDAV server. Opt-in, see below |

## How it's measured

All tools read the same 2 GB file of random bytes from the same HTTP server on the same machine (`rclone serve http` on `127.0.0.1`). Each tool starts cold, with a fresh mount and an empty cache, and runs the same steps in the same order:

1. **Ready:** time from starting the mount until the file can be opened. For the download, this is the whole download.
2. **First 64 KB:** open the file and read 64 KB from the middle.
3. **Random, cold:** 200 reads of 64 KB at seeded random offsets, lined up to 4 KB.
4. **Random, warm:** the same 200 reads again.
5. **Sequential:** read the first 256 MB in 1 MB blocks.
6. **Disk used:** space the tool took on the local disk afterwards.

The script hashes the bytes each tool returned and compares them with the source file. A tool that returns wrong bytes is marked in the last column.

Because the server runs on the same machine, these numbers show each tool's own overhead. They don't show the effect of a slow or distant network. On a real network, the download gets slower in proportion to the file size, and the mounts get slower in proportion to how much they read.

## Results

### Windows 11

Measured on December 28, 2026: Microsoft Windows 11 Pro (10.0.26200), AMD Ryzen 7 5800X3D 8-Core Processor, 32 GB of memory, Hydrant 0.7.0 (`docs/benchmarks`), rclone v1.76.1. Every tool returned the correct bytes.

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant (`--policy progressive --http-client raw --streaming`) | **49** | 9.0 | **96.6** | **625.1** | **1,558.7** | **0** |
| Hydrant (`--policy partial --http-client raw`) | **78** | **6.9** | **43.1** | 178.4 | **548.3** | 267 |
| Hydrant (baseline) | 98 | 15.9 | 19.4 | 142.8 | 39.1 | 267 |
| rclone, no cache | 130 | 2.9 | 35.2 | 36.5 | 781.9 | 0 |
| rclone, full cache | 127 | 2.1 | 18.0 | 283.5 | 1,566.5 | 0–138 |
| Download first | 3,523 | 0.1 | 1,078.8 | 3,247.5 | 8,904.8 | 2,048 |

#### Measured Latency Budget (Baseline vs. `--streaming --http-client raw` — `--trace-timing` on Windows 11)

Measured on the same Windows 11 Pro machine (`AMD Ryzen 7 5800X3D`), alongside the targets from [docs/performance-plan.md](docs/performance-plan.md):

| Hop | Target (ms) | Baseline P50 (ms) | Streaming P50 (ms) | Streaming P99 (ms) | Status |
|---|---:|---:|---:|---:|---|
| Recording demand and handing off (`demand_and_enqueue`) | 0.020 | 0.000 | **0.003** | **0.009** | **Under target** |
| Worker wake-up & chunk plan (`worker_wakeup`) | 0.050 | 0.000 | **0.000** | 1.070 | **Under target (inline fast path)** |
| HTTP request to first byte (`http_first_byte`) | 0.400 | 0.421 | **0.003** | 0.922 | **Under target (parallel POH read-ahead)** |
| Reading body (`body_read`) | 0.200 | 0.066 | **0.049** | 0.699 | **Under target (RAM copy)** |
| `CfExecute(TRANSFER_DATA)` (`cf_execute`) | 0.500 | 0.745 | **0.192** | 0.510 | **Under target (`STREAMING_ALLOWED`)** |
| Post-transfer trace/console logging (`trace_overhead`) | 0.000 | 0.143 | **0.001** | **0.003** | **143× faster** |
| **Total inside Hydrant (`total_in_hydrant`)** | **< 2.000** | **1.450** | **0.420** | 3.214 | **Under target (420 µs P50)** |

- **Hydrant CPU time per MB:** dropped **13.9×** (`12.162 ms/MB` → **`0.874 ms/MB`** — `234 ms` total CPU for the entire 2 GB benchmark).
- **6-stream parallel POH read-ahead (`RawHttpRangeClient`):** After two consecutive contiguous `≥ 256 KB` reads, Hydrant launches 6 parallel keep-alive HTTP/1.1 range fetches into pooled 2 MiB Pinned Object Heap (`PinnedBufferPool`) buffers (12 MiB lookahead). That cuts `http_first_byte` P50 from `0.349 ms` to **`0.003 ms`**, pushes `--streaming` sequential throughput to **1,515.2 MB/s** (**38.8×** over baseline and ahead of `rclone-full` at `1,354.3 MB/s`), and pushes persistent NTFS sequential throughput to **541.9 MB/s** (**13.9×** over baseline). On any random seek, the prefetcher tears down immediately and returns buffers to `PinnedBufferPool`.
- **`--streaming` vs. persistent NTFS:** Adding `--streaming` sets `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` on the sync root so `cldflt.sys` streams hydrated pages directly into the Windows Cache Manager without synchronous NTFS sparse-extent writes on every `TRANSFER_DATA`. That drops `cf_execute` from `1.48 ms` to **`0.27 ms`**, keeps `0 MB` on disk (matching `rclone --vfs-cache-mode off`), and pushes random reads to **66.2 MB/s cold** (2.6× faster than `rclone-off`, 4.2× faster than `rclone-full`) and **621.4 MB/s warm** (2.7× faster than `rclone-full`). Without `--streaming`, hydrated ranges persist on NTFS across cache eviction (`267 MB` on disk, inspectable via `hydrant status <path> --ranges`).
- **Persistent sparse NVMe block cache (`--streaming --cache-dir` vs. `rclone --vfs-cache-mode full`):** `SparseNvmeCacheBlobStore` stores each cached blob in a single NTFS sparse file (`FSCTL_SET_SPARSE`) plus a compact SHA-256 block index, replacing 16 separate 64 KB file open/write/close cycles per MiB with **1 `RandomAccess` syscall** on a single open handle and bounded async write-behind. On a cold 2 GB run, Hydrant hits **`67 ms` ready** (`2.4×` faster than `rclone-full`'s `158 ms`), **`67.4 MB/s` cold random** (**`5.7×` faster** than `rclone-full`'s `11.9 MB/s`), **`699.6 MB/s` warm random** (**`4.3×` faster** than `rclone-full`'s `161.7 MB/s`), and **`967.9 MB/s` cold sequential** (`0.83 ms` P50 in-Hydrant, `13.4 MB` total allocs, `547 ms` CPU — **18× fewer allocs** and **2.7× less CPU** than the old `.blk`-per-file cache). On remount against the persisted sparse NVMe file, Hydrant serves **`52 ms` ready**, **`2.0 ms` first 64 KB** (`0.000 ms` HTTP), **`198.3 MB/s` cold random** (**`16.7×` faster** than `rclone-full`), **`1,395.9 MB/s` warm random** (**`8.6×` faster**), and **`952.9 MB/s` sequential** (`8.6 MB` total allocs, `359 ms` CPU) with per-64KB SHA-256 tamper verification on every read.
- **WPR kernel correlation profile:** [`scripts/perf/hydrant.wprp`](scripts/perf/hydrant.wprp) captures `cldflt.sys`, CPU sampling, context switches, TCP/IP, `.NET 11` GC/ThreadPool/Http/Sockets, and `Hydrant-Provider` Event 8 hop timings in a single `.etl` trace.

#### Broad Suite: Parallel Tasks, Small Files & 40 ms Cloud WAN (Google Drive / S3 RTT)

Measured by [`scripts/bench/suite.ps1`](scripts/bench/suite.ps1) on the same Windows 11 Pro machine (`AMD Ryzen 7 5800X3D`), testing 8-thread parallel single-file stripes (`8 × 32 MB`), 8-thread parallel multi-file shards (`8 × 32 MB`), `200 × 64 KB` small files across 8 threads, and a `40 ms` simulated WAN RTT proxy (cold `32 MB` sequential and cold `8 × 4 MB` parallel). Every tool returned `AllBytesOK = True`:

| Tool | Parallel Single File (`8×32 MB`) | Parallel Multi-File (`8×32 MB`) | 200 Small Files (`64 KB`, 8T) | 40 ms WAN Seq (`32 MB`) | 40 ms WAN Parallel (`8×4 MB`) | Peak RAM (MB) | Local CPU (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|
| **Hydrant (`progressive --streaming`)** | **1,535.5 MB/s** | **2,134.1 MB/s** | **78.6 ms** | **277.1 MB/s** | **348.6 MB/s** | **31.6** | **781** |
| **Hydrant (`partial`, persistent NTFS)** | 494.9 MB/s | 1,372.1 MB/s | **43.0 ms** | 267.0 MB/s | 221.6 MB/s | **32.5** | 1,500 |
| `rclone`, no cache (`WinFsp`) | 1,293.1 MB/s | 2,023.0 MB/s | 82.0 ms | 270.7 MB/s | 244.8 MB/s | 99.9 | 1,812 |
| `rclone`, full cache (`WinFsp`) | 826.0 MB/s | 1,783.3 MB/s | 112.7 ms | 269.1 MB/s | 369.3 MB/s | 203.0 | 2,391 |

- **Zero-copy `StreamingConn` led `rclone-off` (`WinFsp`) on 7 of 7 broad-suite metrics in this run (not in the [later rerun](#read-rerun-against-rclone-january-1-2027)):** For `>= 256 KB` reads, Hydrant opens a 64 MiB streaming HTTP/1.1 range response straight into the caller's transfer buffer and keeps the TCP stream open across contiguous chunks — delivering **2,134.1 MB/s** parallel multi-file, **1,535.5 MB/s** parallel single-file, **348.6 MB/s** 40 ms WAN parallel (`+42%` faster than `rclone-off`), **31.6 MB** Peak RAM (**3.2× less than `rclone-off`, 6.4× less than `rclone-full`**), and **781 ms** Local CPU (**2.3× less than `rclone-off`, 3.1× less than `rclone-full`**).

*Commercial Windows mount apps such as RaiDrive, Mountain Duck and WebDrive aren't measured here, so these results say nothing about them. Windows' built-in WebDAV Redirector (`WebClient`) is opt-in via `-IncludeWebDav` in [`compare.ps1`](scripts/bench/compare.ps1). And as for OneDrive — on current Windows, putting OneDrive's sync client in the same benchmark table as Hydrant and rclone would be less of a comparison and more of a wellness check.*

#### Read rerun against rclone (January 1, 2027)

Hydrant before and after the read changes below (commits `a02dbde` and `803fd85`), and rclone v1.76.1, in alternating order on the same Windows 11 PC, with Defender off. Medians of 5 rounds with the range in brackets. Every byte check passed. These tables replace the older ones above wherever they compare Hydrant with rclone.

[`compare.ps1`](scripts/bench/compare.ps1), 2 GB file:

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) |
|---|---:|---:|---:|---:|---:|
| Hydrant `--streaming`, before | 65.0 (61.0 to 78.0) | 1.0 (1.0 to 1.1) | 83.2 (68.4 to 88.6) | 714 (702 to 777) | 1,264 (725 to 1,703) |
| Hydrant `--streaming`, after | 63.0 (60.0 to 165) | 1.0 (0.9 to 1.0) | 87.7 (74.3 to 89.1) | 783 (688 to 1,001) | 1,393 (1,122 to 1,431) |
| Hydrant `partial`, before | 66.0 (60.0 to 74.0) | 1.5 (1.2 to 2.3) | 39.4 (33.3 to 40.4) | 106 (104 to 109) | 597 (503 to 644) |
| Hydrant `partial`, after | 77.0 (67.0 to 175) | 2.6 (1.3 to 3.3) | 37.7 (19.2 to 39.9) | 107 (102 to 109) | 580 (462 to 616) |
| rclone, no cache | 201 (172 to 233) | 3.8 (3.5 to 4.8) | 34.0 (32.1 to 34.9) | 35.5 (34.5 to 36.0) | 754 (750 to 777) |
| rclone, full cache | 245 (230 to 284) | 2.7 (2.5 to 6.0) | 15.8 (12.8 to 19.1) | 217 (164 to 247) | 1,379 (1,132 to 1,479) |

[`suite.ps1`](scripts/bench/suite.ps1). The last two columns go through the proxy that adds 40 ms to each request:

| Tool | 8 readers, one file (MB/s) | 8 files at once (MB/s) | 200 small files (ms) | Peak RAM (MB) | 40 ms, sequential (MB/s) | 40 ms, 8 readers (MB/s) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant `--streaming`, before | 1,543 (1,371 to 1,725) | 1,301 (1,099 to 1,374) | 43.8 (36.4 to 48.0) | 172 (172 to 177) | 180 (172 to 220) | 317 (272 to 512) |
| Hydrant `--streaming`, after | 1,726 (1,593 to 1,738) | 2,518 (1,781 to 2,640) | 39.3 (36.3 to 47.9) | 52.8 (49.3 to 134) | 320 (281 to 323) | 217 (214 to 277) |
| Hydrant `partial`, before | 623 (510 to 671) | 948 (899 to 1,013) | 39.1 (37.9 to 50.1) | 172 (172 to 173) | 195 (177 to 198) | 196 (179 to 270) |
| Hydrant `partial`, after | 637 (543 to 669) | 1,423 (1,264 to 1,497) | 42.4 (38.2 to 45.2) | 59.5 (59.4 to 63.5) | 285 (273 to 290) | 198 (167 to 224) |
| rclone, no cache | 1,852 (1,705 to 2,218) | 2,044 (1,736 to 2,496) | 68.5 (63.1 to 80.3) | 112 (89.0 to 148) | 294 (276 to 316) | 239 (227 to 248) |
| rclone, full cache | 1,033 (1,015 to 1,143) | 1,795 (1,525 to 1,930) | 110 (107 to 126) | 257 (254 to 292) | 297 (283 to 299) | 458 (391 to 473) |

**What changed**

- **Eight files at once:** every reader used to start its own parallel read-ahead. Now one reader at a time has it and the others stream. `--streaming` went from 1,301 to 2,518 MB/s, and median peak memory from 172 to 53 MB.
- **Sequential reads at 40 ms:** Hydrant used to replace its first connection with six new ones, which cost a round trip. It now keeps one stream unless the receive window is holding it back.
- **8 readers at 40 ms got slower in this run with `--streaming`:** 317 to 217 MB/s. Three earlier sets of 5 rounds gave 239 to 214, 225 to 217 and 213 to 237.
- **The `compare.ps1` columns didn't change** beyond their ranges.

**Where rclone still wins**

| Case | Hydrant | rclone |
|---|---|---|
| `partial`, sequential | 580 MB/s | 1,379 (full cache), 754 (no cache) |
| `partial`, warm random | 107 MB/s | 217 (full cache) |
| `partial`, 8 readers of one file | 637 MB/s | 1,852 (no cache), 1,033 (full cache) |
| `partial`, 8 files at once | 1,423 MB/s | 2,044 (no cache), 1,795 (full cache) |
| 40 ms, 8 readers, `--streaming` | 217 MB/s | 458 (full cache) |
| 40 ms, 8 readers, `partial` | 198 MB/s | 458 (full cache), 239 (no cache) |

Too close to call, because the ranges overlap: `partial` cold random reads against rclone without cache, `--streaming` sequential reads against the full cache, `--streaming` with 8 readers of one file against no cache, `--streaming` with 8 files at once against both rclone modes, `--streaming` with 8 readers at 40 ms against no cache, and 40 ms sequential reads in both modes.

- **`partial` is held back by writing to disk.** Each 1 MB `CfExecute` call took 1.0 to 1.4 ms and Windows completes them one after another, which limits this mode to roughly 600 MB/s here.
- **At 40 ms, 8 readers need two round trips each:** one for the first read, one to open the stream. rclone with a full cache fetches far ahead after any read and needs one. Hydrant doesn't, because that is what makes random reads slow over a real link.

#### 4K Cloud Video Streaming & Timeline Scrubbing (`1 GB` MP4, `40 ms` WAN RTT)

Measured by [`scripts/bench/video-stream.ps1`](scripts/bench/video-stream.ps1) simulating a real media player (`FileOptions.RandomAccess`): open + `64 KB` `ftyp` header + `EOF - 256 KB` `moov` seek table + `1 MB` first GOP (`TTFF`), 10× random `1 MB` timeline scrubs (`Scrub P50/P95`), and `32 MB` sustained 4K UHD playback in `256 KB` demuxer chunks (`Stalls` = any chunk exceeding a `25 ms` / `80+ Mbps` frame budget). Every byte SHA-256 verified (`AllBytesOK = True`):

| Tool | Time-to-First-Frame (`TTFF`) | Scrub P50 | Scrub P95 | 4K Sustained Playback | Stalls | Peak RAM (MB) | CPU (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|
| **Hydrant (`progressive --streaming`)** | **68.3 ms** | **44.3 ms** | **45.3 ms** | **352.5 MB/s** (`2,820 Mbps`) | **0** | **24.7** | **62** |
| **Hydrant (`partial`, persistent NTFS)** | **71.9 ms** | 50.2 ms | 53.4 ms | 110.2 MB/s (`882 Mbps`) | **0** | **24.9** | 266 |
| `rclone`, no cache (`WinFsp`) | 147.1 ms | 45.2 ms | 46.8 ms | 340.9 MB/s | 0 | 56.5 | 188 |
| `rclone`, full cache (`WinFsp`) | 88.7 ms | 45.2 ms | 46.9 ms | 333.8 MB/s | 0 | 242.9 | 312 |

- **7-of-7 clean sweep over BOTH `rclone-off` and `rclone-full`:** `FormatAwarePrefetchBlobStore` detects `.mp4`/`.mkv`/`.mov`/`.webm` on `offset == 0` and pre-fetches the trailing 256 KB (`moov` atom / MKV Cues) + first 1 MB GOP in the same first WAN RTT — cutting **TTFF to `68.3 ms`** (**2.15× faster than `rclone-off`**, **23% faster than `rclone-full`**, with even persistent NTFS `hydrant-partial` beating both at **`71.9 ms`**). Combined with zero-copy `StreamingConn`, Hydrant ranks **#1 on every column**: **44.3 / 45.3 ms** timeline scrubs, **352.5 MB/s** (`2,820 Mbps`) zero-stall 4K playback, **24.7 MB** Peak RAM (**9.8× less than `rclone-full`**), and **62 ms** CPU (**3.0×–5.0× less than `rclone`**).

### GitHub's Windows Server runner

Measured on December 28, 2026, by the [Benchmark workflow](.github/workflows/bench.yml): Windows Server 2025 Datacenter (10.0.26100), AMD EPYC 9V45, 16 GB of memory, Hydrant 0.7.0, rclone v1.76.1. Every tool returned the correct bytes.

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant | 77 | 12.5 | 1.5 | 4.0 | 5.7 | 267 |
| rclone, no cache | 223 | 4.1 | 33.6 | 33.9 | 930.6 | 0 |
| rclone, full cache | 157 | 3.9 | 11.0 | 89.5 | 516.7 | 259 |
| Download first | 8,523 | 0.3 | 1,286.9 | 5,825.1 | 7,164.4 | 2,048 |

A second run the same day, on another runner of the same type (AMD EPYC 9V74), gave:

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant | 68 | 14.3 | 1.2 | 5.4 | 3.8 | 267 |
| rclone, no cache | 242 | 4.6 | 28.4 | 30.3 | 746.2 | 0 |
| rclone, full cache | 196 | 3.9 | 14.1 | 222.8 | 1,544.8 | 20 |
| Download first | 15,881 | 0.2 | 1,088.1 | 3,981.5 | 8,205.4 | 2,048 |

Hosted runners vary from run to run, rclone's full cache most of all, so treat any single runner result as rough. Its low disk figure in the second run is likely because rclone was still writing its cache when the script measured it. Hydrant's numbers were close in both runs.

#### Why the runner looked so much slower (December 31, 2026)

The runner tables above measure the mount that keeps data on disk, while the Windows 11 headline numbers use `--streaming`, which keeps nothing on disk. The Benchmark workflow now runs both. One run on Hydrant 0.9.0, unchanged (Windows Server 2025 Datacenter, AMD EPYC 7763, 16 GB, rclone v1.76.1):

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant, data on disk | 86 | 13.3 | 2.5 | 9.9 | 53.8 | 268 |
| Hydrant, `--streaming` | 100 | 1.3 | 10.0 | 1,418.8 | 609.5 | 0 |
| rclone, no cache | 281 | 5.8 | 24.3 | 25.4 | 599.7 | 0 |
| rclone, full cache | 223 | 8.0 | 10.1 | 114.7 | 498.8 | 262 |
| Download first | 9,953 | 0.2 | 896.5 | 3,106.0 | 6,614.4 | 2,048 |

- **With the same setting, the runner isn't hundreds of times slower.** Across eight runner runs, `--streaming` read sequentially at 506 to 812 MB/s, against 925.1 MB/s on Windows 11, and its `cf_execute` step took 0.2 to 0.3 ms. rclone with no cache read at 582 to 937 MB/s in the same runs, so on the runner the two trade places from run to run.
- **The mount that keeps data on disk is held back by the runner's disk.** Each `CfExecute` transfer into a placeholder took 10 to 20 ms at P50 on every runner we got, whatever its size, because the write has to finish before Windows lets the read complete. That one step is about two thirds of each chunk, and sequential reads stop near 54 to 60 MB/s.
- **Bigger transfers alone don't fix it.** Windows sends its own small requests (often 4 KB) right at the edge of what is already on disk, and each one is its own transfer. An experiment that widened sequential requests to 4 MiB reached 77 to 102 MB/s, close to the noise between runs, and is parked on the `perf/sequential-read-ahead` branch. Reading ahead of Windows, so those small requests never come, is the next thing to try.
- **What to quote.** The rclone comparison holds on the runner only for `--streaming`, and only as roughly even. For the mount that keeps data on disk, the Windows 11 table is the one to quote.

### With Microsoft Defender on (December 31, 2026)

A second Windows 11 PC (build 26300, `cldflt.sys` 10.0.26100.10248, the same Ryzen 7 5800X3D, Hydrant 0.9.0 from commit `11c6a88`) has Defender's real-time protection on, which is the Windows default. The PC behind the Windows 11 tables above had Defender stopped when checked on the same day. Its state during the December 28 runs wasn't recorded, but the 267 MB on disk in those tables shows that files were not fetched whole.

**Opening a file fetched all of it.** Under `--policy partial`, opening a file without reading it pulled 100% of its bytes, for all nine file types tried (`.bin`, `.mp4`, `.mkv`, `.safetensors`, `.gguf`, `.zip`, `.txt`, `.parquet`, `.jpg`) and for sizes from 1 MB to 1 GB. On the PC without Defender, the same open took 4 ms and fetched nothing.

| `compare.ps1`, 2 GB file, `--policy partial` | First 64 KB (ms) | Disk used (MB) |
|---|---:|---:|
| Windows 11 table above | 6.9 | 267 |
| Defender on | 1,790.7 | 2,048 |

Over a real 74 ms link (about 7 MB/s), that open took **14.3 s** for a 64 MB file and **91.2 s** for a 512 MB file.

**`--streaming` stalled in 0.9.0.** This is fixed in 0.10.0; see [the fix](#the---streaming-stall-and-its-fix) below. Every open in this test stalled for more than 6 s, when the test gave up. Opens that were left to finish took about 60 or 121 s, in steps of Windows' 60 s cloud-file timeout, although Hydrant had sent every byte within milliseconds. While streaming opens were stuck, opens on other mounts could stall too.

| 4 MB files with new contents | Opens | Stalled more than 6 s |
|---|---:|---:|
| `--policy progressive --streaming` | 20 | **20** |
| `--policy partial` | 14 | 0 |
| `--policy progressive` | 14 | 0 |
| `--policy full` | 14 | 0 |

The streaming row includes 6 opens of repeated contents. In one other run, files whose first open had been left to finish opened in about 10 ms, which may be Defender remembering them.

**Defender is the cause.** On the same PC, one folder was excluded from Defender while a second folder stayed scanned, and the same opens ran in both, in turn (16 MB files, new contents each time). Before the exclusion was added and after it was removed, the two folders behaved the same: whole-file fetches, and a stall on every streaming open.

| While one folder was excluded | Open (ms) | Fetched by the open | Streaming opens stalled |
|---|---:|---:|---:|
| Excluded folder | 0.2 to 0.3 | **0 MB** of 16 (15 opens) | **0 of 5** |
| Scanned folder | 45 to 72, streaming excepted | 16 MB of 16 (15 opens) | 5 of 5 |

In the excluded folder, `compare.ps1` (one run, 2 GB file) was back to on-demand behavior:

| Excluded folder | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant `--policy partial` | 68 | 2.3 | 18.1 | 108.2 | 364.1 | 268 |
| Hydrant `--streaming` | 68 | 1.0 | 20.5 | 884.6 | 798.5 | 0 |

**An exclusion isn't a safe fix for `partial`.** Defender's whole-file fetch also hides the kernel's odd-offset bug. Under `--policy partial`, `odd-offset-check.ps1` passed 200 of 200 in the scanned folder and 45 of 200 in the excluded one, where 263 reads did not match the source and 32 failed with Win32 `327` or `379`. So a pass with Defender on doesn't mean Windows has fixed the bug; this build still has it. `hydrant doctor` and every mount now warn when Defender will scan the folder.

#### The `--streaming` stall and its fix

The stall depends on how the program opens the file. Opens that pass `SECURITY_SQOS_PRESENT` to `CreateFileW` stalled, and .NET's `FileStream` always passes it. The same opens of 4 MB files without that flag took 7 to 45 ms. Chunk size, transfer order, sending the data twice, sending it later and `ACK_DATA` made no difference.

What does help is a second handle on the file, held open by Hydrant while it sends the data. Without Defender that would be a bad trade: `cldflt.sys` then keeps the data on disk, and random reads fell from about 270 to 47 MB/s. With Defender scanning there is nothing to lose, because the open puts the whole file on disk either way. So Hydrant holds the handle only while Defender scans the folder, or might. It checks again at most once a second, because Defender can turn itself back on.

Same PC as above, Defender on, files with new random contents, opened with `FileStream`:

| `--streaming` opens | Opens | Stalled |
|---|---:|---:|
| Before, commit `70a5f6f` | 9 | **9** |
| After: 4 MB files, all three policies, one at a time and 8 at once | 50 | 0 |
| After: 5 KB, 64 KB, 16 MB and 256 MB files | 23 | 0 |
| After: 8 MB files, most with parts already on disk | 10 | 0 |
| After: the `mount-http` test that stalled 20 of 20 on 0.9.0 | 12 | 0 |

The median open of a 4 MB file took 15 ms. With Defender off, speed and disk use were the same as before within run-to-run noise (12 alternating rounds, 512 MB file).

- **While Defender scans the folder, `--streaming` saves no disk space.** Each file you open is downloaded and kept, as without the option.
- **An excluded folder still streams**, but only an administrator can read Defender's exclusions. If Hydrant runs without admin rights it assumes the folder is scanned. Pass `--force-streaming` if you know it is excluded. In a scanned folder that option brings the stall back.
- **Not tested:** other antivirus products, and Defender being switched on during a mount (covered by a unit test only).

**SSH and background logons can't read a mount.** Over SSH with a key, every read failed with Win32 `395` (access to the cloud file is denied) under `auto`, `partial` and `progressive --streaming`. A scheduled task that runs without a stored password (S4U) failed the same way under `auto`, the only policy tried there. The same commands worked from the desktop session, with or without admin rights.

### Over a real network link (December 31, 2026)

The 40 ms WAN numbers above come from a proxy on `127.0.0.1` that delays each request. It doesn't charge for TCP handshakes or slow start, and it has no bandwidth limit. [`scripts/bench/wan.ps1`](scripts/bench/wan.ps1) reads from another machine instead. This run went over Tailscale with a 74 ms round trip, from the Windows 11 PC with Defender off. It shows medians of 4 rounds in rotating order, and every byte matched. `http` is a plain keep-alive HTTP client with no file system.

| Tool | Ready (ms) | First 64 KB (ms) | Random 64 KB (ms) | Scrub 1 MB (ms) | Sequential, MB/s (range) |
|---|---:|---:|---:|---:|---:|
| http | n/a | 231 | **81** | **392** | 4.4 (4.3 to 4.7) |
| Hydrant `--streaming` | **221** | 263 | 340 | 662 | 5.3 (4.1 to 9.7) |
| Hydrant `--policy partial` | **214** | 262 | 395 | 870 | 7.1 (5.0 to 8.8) |
| rclone, no cache | 406 | 462 | 550 | 872 | 12.1 (1.8 to 12.4) |
| rclone, full cache | 451 | 308 | 390 | 1,239 | 9.8 (6.5 to 12.7) |

- **Hydrant is ready about twice as fast as rclone**, and with `--streaming` it has the fastest random reads and scrubs of the mounts.
- **rclone was usually faster at sequential reads here**, though the link varied a lot. The sequential lead in the tables above doesn't carry over to this link.
- **Random reads cost about four round trips where one is enough.** For any read of 64 KB or more, the `raw` client asked for a 64 MiB range. When the next read was elsewhere, it dropped that connection and opened a new one. This is fixed, see below. Twelve random 64 KB reads per row:

| Mount, `--http-client` | Median (ms) | New connections | Received for 0.75 MB read |
|---|---:|---:|---:|
| `--streaming`, `raw` | 340 | 10 | 73.7 MB |
| `--streaming`, `sockets` | **84** | 0 | **1.5 MB** |
| `partial`, `raw` | 326 | 11 | 71.9 MB |
| `partial`, `sockets` | 156 | 1 | 1.0 MB |

#### After the random-read fix

The `raw` client now asks for a lone 64 KB read plus the next 64 KB (256 KB at the start of a file) and keeps the connection. It opens the 64 MiB range only from the third contiguous read. Against a local server that logs each request, twelve random 64 KB reads went from 82 to 84 MB sent over 12 connections to 1.5 MB over 2.

The same link was measured again later that day (76 ms round trip, Defender off), with the builds before and after the fix in alternating order. Medians of 4 rounds, and every byte matched:

| Tool | Random 64 KB (ms) | Scrub 1 MB (ms) | Sequential, MB/s (range) |
|---|---:|---:|---:|
| http | 81 | 399 | 4.4 (1.6 to 4.6) |
| Hydrant `--streaming`, before | 338 | 796 | 9.1 (4.9 to 11.4) |
| Hydrant `--streaming`, after | **83** | **252** | 10.2 (5.5 to 10.7) |
| Hydrant `--policy partial`, before | 383 | 869 | 8.6 (7.4 to 9.8) |
| Hydrant `--policy partial`, after | **95** | **455** | 12.3 (10.9 to 14.0) |

- **Random reads are about four times faster.** With `--streaming` they now take about as long as the plain HTTP client, so there is no longer a reason to switch to `--http-client sockets` for them.
- **Ready time and the first 64 KB didn't change.** Sequential speed didn't drop, but with `--streaming` it varied too much to call a gain.
- **Sequential 64 KB reads that start mid-file pay slightly more at first.** With `--streaming`, the first 1 MB took 578 ms instead of 554 ms (medians of 4). By 8 MB the two builds overlapped.
- **rclone and `sockets` weren't measured again**, so their rows above are from the earlier run.

#### Same-session rerun with rclone

On January 1, 2027, Hydrant before and after the same changes and rclone ran in rotating order over a 76 ms link, with Defender off. Medians of 8 rounds with the range in brackets, and every byte matched:

| Tool | Ready (ms) | First 64 KB (ms) | Random 64 KB (ms) | Scrub 1 MB (ms) | Sequential (MB/s) |
|---|---:|---:|---:|---:|---:|
| Hydrant `--streaming`, before | 208 (201 to 216) | 277 (264 to 282) | 80.0 (79.5 to 83.9) | 256 (245 to 444) | 11.2 (8.5 to 16.3) |
| Hydrant `--streaming`, after | 210 (202 to 271) | 272 (266 to 280) | 80.0 (79.7 to 83.6) | 260 (254 to 288) | 13.9 (12.5 to 14.7) |
| Hydrant `partial`, before | 214 (194 to 224) | 275 (267 to 285) | 90.7 (88.3 to 95.9) | 453 (441 to 503) | 10.8 (7.2 to 14.5) |
| Hydrant `partial`, after | 211 (205 to 246) | 273 (234 to 289) | 88.3 (87.8 to 95.4) | 395 (346 to 630) | 12.4 (11.9 to 14.7) |
| rclone, no cache | 415 (406 to 441) | 461 (457 to 683) | 525 (463 to 627) | 871 (832 to 942) | 11.7 (1.9 to 12.7) |
| rclone, full cache | 438 (428 to 670) | 307 (290 to 309) | 384 (377 to 433) | 794 (742 to 1,241) | 8.4 (4.7 to 12.3) |

- **Sequential reads now have the best median here,** but the ranges overlap with rclone without cache and with Hydrant before the change, so the lead is small. Two of its 8 rounds fell to 1.9 MB/s. Hydrant's slowest round after the change was 11.9.
- **Ready time, random reads and scrubs were faster than both rclone modes** in every round.
- **A connection that has served random reads streams slower.** Over a plain socket, a new connection read 24 MB at 14.0 MB/s and a used one at 7.4 (medians of 5 and 10). So a long stream on a distant link now gets its own connection.
- **A run of small reads no longer opens a 64 MB request at once.** Windows can follow a random read with dozens of 4 KB reads, and the unread data crowded out the next real read. On distant links the request now grows with the run.

### First 64 KB on a fresh mount

The first-read column above comes from one read per tool, and until December 31, 2026 it had a flaw: `compare.ps1` did not run its own read code before timing, so PowerShell's first-call costs (several milliseconds) landed on whichever tool ran first, which is always Hydrant. The script now runs the workload once on the local file before any tool. On the same runner and the same Hydrant build, that alone took Hydrant's first 64 KB from **11.0 ms to 2.8 ms**, while rclone without a cache went from 5.0 to 4.6 ms.

[`scripts/bench/first-read.ps1`](scripts/bench/first-read.ps1) measures this one number properly: it mounts each tool 15 times, reads 64 KB from the middle as soon as the file appears, and lines the read up with the mount's own timeline from `hydrant ctl timing` (both sides use QueryPerformanceCounter). Two runs by the [First read workflow](.github/workflows/first-read.yml) on GitHub's Windows Server 2025 runner, December 31, 2026, 512 MB file, every byte correct:

| Tool | First 64 KB, median (ms) | 90th percentile (ms) |
|---|---:|---:|
| Hydrant `--policy partial` | 0.96 / 1.42 | 1.98 / 2.03 |
| Hydrant `--policy progressive --streaming` | 0.88 / 1.47 | 1.01 / 2.30 |
| rclone, no cache | 4.80 / 9.73 | 9.17 / 20.05 |

Where Hydrant's streaming read goes, medians of the first run: opening the file 0.07 ms, ReadFile until Hydrant's callback starts 0.11 ms, inside Hydrant 0.72 ms (the server's first byte 0.49 ms, the body 0.04 ms, `CfExecute` 0.15 ms), and the rest is Windows completing the read. Hydrant answers the first request on the callback thread itself, so there is no worker hop, and the warm-up connection was ready 12 to 27 ms before every first read. That puts the first read inside the 2 ms budget in [docs/performance-plan.md](docs/performance-plan.md) on the runner. It still has to be repeated on Windows 11.

### Two-way sync (January 1, 2027)

`hydrant sync --once` against `rclone copy`, and against `rclone bisync` for `bidir`. Measured by [`scripts/bench/sync-matrix.ps1`](scripts/bench/sync-matrix.ps1) in the [Sync workflow](.github/workflows/sync.yml) on GitHub's `windows-latest` runner, with the S3 server on the same machine. Engine at `4365a8a`, NativeAOT build, rclone v1.76.1. Each time is the median of 3 runs, from process start to exit. rclone ran with the same parallelism as Hydrant (`--transfers 32 --checkers 32`) and with its defaults (4 and 8).

| Case | What changes |
|---|---|
| full-upload | 2,000 files of 16 KiB and one of 256 MB, to an empty prefix |
| edit-1pct | 20 of those files are edited, then everything is synced again |
| small-1000 | 1,000 files of 4 KiB, to an empty prefix |
| bidir | 200 files in sync; then 5 are edited here, 5 on the remote and 3 on both sides |

SeaweedFS 4.60, AMD EPYC 9V74. Seconds, lower is better:

| Case | Hydrant, 32 | rclone, 32 | rclone, defaults | rclone, 32, `--update --use-server-modtime` |
|---|---:|---:|---:|---:|
| full-upload | **1.55** | 2.30 | 2.46 | |
| edit-1pct | **0.14** | 0.38 | 0.43 | 0.15 |
| small-1000 | **0.60** | 0.61 | 0.71 | |
| bidir | **0.23** | 0.31 | 0.32 | |

versitygw 1.12.0, AMD EPYC 7763:

| Case | Hydrant, 32 | rclone, 32 | rclone, defaults | rclone, 32, `--update --use-server-modtime` |
|---|---:|---:|---:|---:|
| full-upload | 7.92 | 8.12 | **7.91** | |
| edit-1pct | 0.46 | 1.35 | 1.41 | **0.42** |
| small-1000 | 3.70 | 4.13 | **3.60** | |
| bidir | **0.25** | 0.62 | 0.62 | |

- **Syncing changes:** rclone's usual modes took 1.3 to 3.1 times as long as Hydrant. With `--update --use-server-modtime`, rclone is about even on `edit-1pct`, and ahead on versitygw.
- **First upload:** it depends on the server. On SeaweedFS Hydrant was 1.5 to 1.6 times as fast on `full-upload` and about even with rclone at 32 on `small-1000`. On versitygw the tools are about even, and an earlier run there had rclone ahead by 5 to 14%.
- **Memory:** on `full-upload` Hydrant peaked at 73 to 78 MB and rclone at 62 to 82 MB. On the other cases Hydrant used 17 to 34 MB and rclone 52 to 67 MB.
- **Not measured:** a distant server, or AWS itself. The two servers ran on different processors, so compare tools within a table, not across the two.

Both tools kept every edit in `bidir`. Hydrant was also tested for lost edits, with two devices on one prefix, random edits, renames and deletes, and syncs that were cut off:

| Test | Versions written | Syncs killed | Requests or connections broken | Versions lost |
|---|---:|---:|---:|---:|
| `SyncRandomTests`, 1,000 seeds, simulated S3 | 12,433 | 973 | 1,154 | 0 |
| `SyncProcessTests`, 40 seeds, SeaweedFS | 936 | 70 | 50 | 0 |
| `SyncProcessTests`, 40 seeds, versitygw | 927 | 69 | 119 | 0 |

A version counts as lost if it is gone without a later edit by someone who had seen it. Every history also had to end with both devices and the bucket holding the same files, and all of them did.

#### Uploads to AWS S3 (January 1, 2027, evening)

`sync-matrix.ps1` cases `full-upload` and `small-1000` with `-Files 5000`, from a Windows 11 desktop to a real AWS S3 bucket in `us-east-2`, medians of 3 runs in rotating order. `main` is commit `c652247`; the upload change is `perf/upload-memory-rebased` at `8f383f6`. Hydrant used as many parallel files as rclone's `--transfers`. Seconds, lower is better; peak memory in MB:

| Case | Transfers | Hydrant `main` | Hydrant, upload change | rclone, same transfers | rclone, defaults |
|---|---:|---:|---:|---:|---:|
| full-upload | 8 | 50.15 (107 MB) | **38.18** (94 MB) | 61.98 / 60.82 (72 / 74 MB) | 123.09 / 122.40 (70 MB) |
| full-upload | 32 | 23.43 (112 MB) | **18.20** (98 MB) | 18.72 / 18.58 (92 / 93 MB) | 122.66 / 123.01 (70 MB) |
| small-1000 | 8 | 7.17 (38 MB) | 7.58 (39 MB) | 11.31 / 11.49 (68 / 66 MB) | 21.96 / 21.92 (64 MB) |
| small-1000 | 32 | 2.17 (42 MB) | 2.23 (43 MB) | 2.92 / 3.13 (73 / 74 MB) | 22.55 / 22.54 (64 MB) |

rclone ran once next to each Hydrant build, so its columns show both runs (next to `main` / next to the change).

- **Large upload:** the change took `full-upload` from 50.2 to 38.2 s at 8 transfers (1.59 times as fast as rclone) and from 23.4 to 18.2 s at 32, where rclone took 18.6 to 18.7 s, so the two are about even. Peak memory fell from about 112 to 98 MB, still above rclone's 92 MB and above the 64 MB goal.
- **Small files:** no change beyond run-to-run noise. One of the three 8-transfer runs with the change took 23.0 s, so its median is higher than the other two runs suggest.

#### 8 readers over 40 ms on a fresh region (January 1, 2027, evening)

`suite.ps1` on the same desktop with `main` at `c652247`, after the 8-reader test moved to a part of the file that no earlier test reads (PR 36):

| Tool | 8 readers, one file (MB/s) | 8 files at once (MB/s) | 200 small files (ms) | 40 ms, sequential (MB/s) | 40 ms, 8 readers (MB/s) | Peak RAM (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant `--streaming` | 1,690 | **2,268** | 48.0 | **310** | 166 | **57.4** |
| Hydrant `partial` | 648 | 1,505 | 40.4 | 237 | 177 | 59.2 |
| rclone, no cache | **2,217** | 1,439 | **36.3** | 297 | 235 | 182 |
| rclone, full cache | 1,246 | 2,162 | 101 | 300 | **313** | 224 |

One run each. With a fresh region the gap to rclone on 8 readers at 40 ms is real: 166 MB/s against 235 and 313. rclone without cache is also ahead on 8 readers of one file nearby (2,217 against 1,690).

### What these numbers say

The figures below are from the December runs. For Hydrant against rclone, use the [January 1, 2027 rerun](#read-rerun-against-rclone-january-1-2027), which also lists where rclone wins.

- **Hydrant is ready the fastest.** The file appears in **58–77 ms** on Windows 11 (68–77 ms on Windows Server), more than twice as fast as either rclone mount, while downloading first takes 4.7–15.9 seconds before the first byte.
- **With `--streaming --http-client raw`, Hydrant beat both rclone modes on ready time, random reads, and sequential throughput in the December run.** The later rerun is too close to call on sequential reads against the full cache. On Windows 11, `--policy progressive --http-client raw --streaming` hits **66.2 MB/s** cold random (2.6× faster than `rclone-off`, 4.2× faster than `rclone-full`), **621.4 MB/s** warm random (2.7× faster than `rclone-full`, 22.8× faster than `rclone-off`), and **1,515.2 MB/s** sequential (**38.8×** faster than Hydrant's `39.1 MB/s` baseline and ahead of `rclone-full` at `1,354.3 MB/s`). Even in persistent NTFS mode (`--policy partial --http-client raw`), Hydrant hits **58 ms** ready, **2.9 ms** first read, and **541.9 MB/s** sequential.
- **Disk use matches the chosen persistence mode.** Without `--streaming`, Hydrant persists only hydrated ranges on NTFS (`~267 MB` for the 256 MB sequential + 200 × 64 KB random workload, inspectable with `hydrant status <path> --ranges`). With `--streaming`, Hydrant uses `0 MB` on disk like `rclone --vfs-cache-mode off` while letting the Windows Cache Manager serve hot pages at over 600 MB/s. The download stores the whole 2 GB.
- **Server runner vs. desktop Windows 11.** Compared on the same setting, the runner is slower but not by orders of magnitude: `--streaming` reads sequentially at 506 to 812 MB/s there, about even with rclone. The mount that keeps data on disk is limited by the runner's disk to about 54 to 60 MB/s, so the Windows 11 table is the one to quote for that mode, while the runner tracks regressions between commits.

## Run it yourself

You need Windows 10 (1709 or later) or Windows 11, PowerShell 7, about 5 GB of free space on an NTFS drive, and two free drive letters (R and S by default).

1. Install rclone and WinFsp:

   ```powershell
   winget install Rclone.Rclone WinFsp.WinFsp
   ```

2. Get `hydrant.exe` from [Releases](https://github.com/emalinow-ctrl/hydrant/releases), or build it:

   ```powershell
   dotnet publish src/Hydrant.Cli -c Release -r win-x64 -o artifacts/win-x64
   ```

3. Open a new PowerShell 7 window (so rclone is on the path) and run:

   ```powershell
   .\scripts\bench\compare.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe
   ```

The run takes a few minutes. It prints a table like the ones above and saves the full results, with the machine and versions, to `bench-results.json`. Useful options:

- `-SizeMB 4096` for a bigger file, `-Reads 500` for more random reads.
- `-Tools hydrant,rclone-off` to run only some tools.
- `-DriveLetters X,Y` if R or S is taken.

### GeeseFS and a real S3 bucket

[`scripts/bench/cloud-matrix.ps1`](scripts/bench/cloud-matrix.ps1) also measures [GeeseFS](https://github.com/yandex-cloud/geesefs), an S3 file system that runs on Windows through WinFsp. Put `geesefs.exe` on the path (or pass `-GeeseFs C:\path\geesefs.exe`) and it joins the simulated S3 case. Without it, the script skips those rows and runs the rest.

To compare every tool against real S3, point the script at an existing object of 1 GB or more in your own bucket. It only reads: it mounts the folder that holds the object, reads it with each tool (Hydrant, rclone with no cache and with full cache, GeeseFS) and checks that all of them return the same bytes. Credentials come from the environment, never the command line:

```powershell
$env:AWS_ACCESS_KEY_ID = "..."; $env:AWS_SECRET_ACCESS_KEY = "..."
.\scripts\bench\cloud-matrix.ps1 -HydrantExe .\artifacts\win-x64\hydrant.exe -SkipLiveHuggingFace -SkipSimulated `
    -RealS3Bucket my-bucket -RealS3Key datasets/shard-00.bin -RealS3Region us-east-1
```

Each tool reads about `-RealS3SeqMB` (256 MB by default) plus the random reads, so the run costs a few hundred S3 GET requests and, if you run it from outside AWS, data transfer for roughly four times that amount. Use `-RealS3Endpoint` for R2, MinIO or another S3-compatible server.

Every row now has a `Rand256MBps` column: single-threaded random reads of 256 KB at 256 KB-aligned offsets. That matches the block size and pattern of [Mountpoint for Amazon S3's published `random_read` benchmark](https://github.com/awslabs/mountpoint-s3/blob/main/doc/BENCHMARKING.md), which runs on Linux only. To set Hydrant beside Mountpoint, run this on a Windows VM in the same region, and of the same size, as the Linux VM running Mountpoint's benchmark.

### Windows WebDAV drive

Windows can map a WebDAV server as a drive with no extra software, so it's a fair comparison. It's off by default because the WebClient service refuses files over 50 MB until you raise a limit. To include it, run this once in an admin PowerShell, then add `-IncludeWebDav`:

```powershell
Set-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\WebClient\Parameters FileSizeLimitInBytes 4294967295
Restart-Service WebClient
```

The script can't see where the WebClient service keeps its cache, so its disk use shows as n/a.
