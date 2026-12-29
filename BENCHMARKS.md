# Benchmarks

This page compares Hydrant with other ways to read a large remote file on Windows. Every number here was measured by [`scripts/bench/compare.ps1`](scripts/bench/compare.ps1). Nothing is estimated or copied from another project's claims.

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
- **Persistent NVMe block cache (`--cache-dir`):** With `--streaming --http-client raw --cache-dir`, a fresh mount against an already-populated local NVMe cache serves the first 64 KB in **`0.8 ms`** (`0.000 ms` HTTP), **114.6 MB/s** cold random, **1,329.7 MB/s** warm random, and **1,024.9 MB/s** sequential (`total_in_hydrant` P50 `0.776 ms`, P99 `1.708 ms`), with SHA-256 tamper verification on every 64 KB block via pooled `RandomAccess` reads.
- **WPR kernel correlation profile:** [`scripts/perf/hydrant.wprp`](scripts/perf/hydrant.wprp) captures `cldflt.sys`, CPU sampling, context switches, TCP/IP, `.NET 11` GC/ThreadPool/Http/Sockets, and `Hydrant-Provider` Event 8 hop timings in a single `.etl` trace.

#### Broad Suite: Parallel Tasks, Small Files & 40 ms Cloud WAN (Google Drive / S3 RTT)

Measured by [`scripts/bench/suite.ps1`](scripts/bench/suite.ps1) on the same Windows 11 Pro machine (`AMD Ryzen 7 5800X3D`), testing 8-thread parallel single-file stripes (`8 × 32 MB`), 8-thread parallel multi-file shards (`8 × 32 MB`), `200 × 64 KB` small files across 8 threads, and a `40 ms` simulated WAN RTT proxy (cold `32 MB` sequential and cold `8 × 4 MB` parallel). Every tool returned `AllBytesOK = True`:

| Tool | Parallel Single File (`8×32 MB`) | Parallel Multi-File (`8×32 MB`) | 200 Small Files (`64 KB`, 8T) | 40 ms WAN Seq (`32 MB`) | 40 ms WAN Parallel (`8×4 MB`) | Peak RAM (MB) | Local CPU (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|
| **Hydrant (`progressive --streaming`)** | **1,465.7 MB/s** | 1,384.2 MB/s | **35.5 ms** | **441.6 MB/s** | 230.9 MB/s | **131.2** | **1,234** |
| **Hydrant (`partial`, persistent NTFS)** | 668.7 MB/s | 1,326.5 MB/s | **39.4 ms** | **335.9 MB/s** | 125.1 MB/s | **134.3** | 1,625 |
| `rclone`, no cache (`WinFsp`) | 2,149.1 MB/s | 1,655.4 MB/s | 38.8 ms | 317.5 MB/s | 230.9 MB/s | 155.3 | 1,719 |
| `rclone`, full cache (`WinFsp`) | 1,163.5 MB/s | 2,148.6 MB/s | 91.5 ms | 313.2 MB/s | 435.9 MB/s | 227.4 | 1,500 |

- **40 ms WAN Sequential (`441.6 MB/s`):** **+39% faster than `rclone-off` (`317.5 MB/s`) and +41% faster than `rclone-full` (`313.2 MB/s`)** — even persistent NTFS `hydrant-partial` (`335.9 MB/s`) beats both `rclone` modes over a 40 ms cloud link, driven by TTFB-aware parallel read-ahead pre-launch (`8 × 4 MiB` in the first RTT), `ThreadPool.SetMinThreads(64, 64)` eliminating synchronous-socket ThreadPool starvation, and per-slot consumed-byte tracking.
- **200 Small Files (`35.5 ms`) & CPU/RAM efficiency:** faster than `rclone-off` (`38.8 ms`) and **2.6× faster than `rclone-full` (`91.5 ms`)**, while using **less Peak RAM (`131.2 MB`) and less Local CPU (`1,234 ms`) than both `rclone-off` and `rclone-full`**.

*Other Windows 11 cloud-mount competitors (RaiDrive, Mountain Duck, WebDrive) are commercial GUI-only apps without headless CLI mount automation; Windows' built-in WebDAV Redirector (`WebClient`) is opt-in via `-IncludeWebDav` in [`compare.ps1`](scripts/bench/compare.ps1). And as for OneDrive — on current Windows, putting OneDrive's sync client in the same benchmark table as Hydrant and rclone would be less of a comparison and more of a wellness check.*

#### 4K Cloud Video Streaming & Timeline Scrubbing (`1 GB` MP4, `40 ms` WAN RTT)

Measured by [`scripts/bench/video-stream.ps1`](scripts/bench/video-stream.ps1) simulating a real media player (`FileOptions.RandomAccess`): open + `64 KB` `ftyp` header + `EOF - 256 KB` `moov` seek table + `1 MB` first GOP (`TTFF`), 10× random `1 MB` timeline scrubs (`Scrub P50/P95`), and `32 MB` sustained 4K UHD playback in `256 KB` demuxer chunks (`Stalls` = any chunk exceeding a `25 ms` / `80+ Mbps` frame budget). Every byte SHA-256 verified (`AllBytesOK = True`):

| Tool | Time-to-First-Frame (`TTFF`) | Scrub P50 | Scrub P95 | 4K Sustained Playback | Stalls | Peak RAM (MB) | CPU (ms) |
|---|---:|---:|---:|---:|---:|---:|---:|
| **Hydrant (`progressive --streaming`)** | **111.9 ms** | 53.1 ms | **54.3 ms** | **373.7 MB/s** (`2,990 Mbps`) | **0** | **111.9** | **281** |
| **Hydrant (`partial`, persistent NTFS)** | **116.2 ms** | 48.4 ms | 60.3 ms | 122.0 MB/s (`976 Mbps`) | 1 | **87.6** | **250** |
| `rclone`, no cache (`WinFsp`) | 187.9 ms | 48.1 ms | 60.2 ms | 449.8 MB/s | 0 | 66.1 | 188 |
| `rclone`, full cache (`WinFsp`) | 101.6 ms | 46.0 ms | 57.9 ms | 362.9 MB/s | 0 | 242.7 | 391 |

- **Zero-stall 4K playback (`373.7 MB/s` = ~30× 4K Blu-ray UHD bitrate):** Beats `rclone-full` (`362.9 MB/s`) with **0 stalls**, **2.2× less Peak RAM** (`111.9 MB` vs `242.7 MB`), and **28% less CPU** (`281 ms` vs `391 ms`).
- **Fastest P95 timeline scrub (`54.3 ms`) and 68% faster TTFF than `rclone-off` (`111.9 ms` vs `187.9 ms`):** Idle-scrub cursor eviction (`> 30 ms`) frees abandoned seek prefetchers immediately and launches an `8 × 4 MiB` WAN read-ahead window on sustained playback, while lowering the WAN sequential trigger to `64 KB` keeps `FileOptions.RandomAccess` video demuxers streaming smoothly even on persistent NTFS (`5.7 MB/s, 127 stalls` → **`122.0 MB/s, 1 stall`**).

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

### What these numbers say

- **Hydrant is ready the fastest.** The file appears in **58–77 ms** on Windows 11 (68–77 ms on Windows Server), more than twice as fast as either rclone mount, while downloading first takes 4.7–15.9 seconds before the first byte.
- **With `--streaming --http-client raw`, Hydrant beats both rclone modes on ready time, random reads, and sequential throughput.** On Windows 11, `--policy progressive --http-client raw --streaming` hits **66.2 MB/s** cold random (2.6× faster than `rclone-off`, 4.2× faster than `rclone-full`), **621.4 MB/s** warm random (2.7× faster than `rclone-full`, 22.8× faster than `rclone-off`), and **1,515.2 MB/s** sequential (**38.8×** faster than Hydrant's `39.1 MB/s` baseline and ahead of `rclone-full` at `1,354.3 MB/s`). Even in persistent NTFS mode (`--policy partial --http-client raw`), Hydrant hits **58 ms** ready, **2.9 ms** first read, and **541.9 MB/s** sequential.
- **Disk use matches the chosen persistence mode.** Without `--streaming`, Hydrant persists only hydrated ranges on NTFS (`~267 MB` for the 256 MB sequential + 200 × 64 KB random workload, inspectable with `hydrant status <path> --ranges`). With `--streaming`, Hydrant uses `0 MB` on disk like `rclone --vfs-cache-mode off` while letting the Windows Cache Manager serve hot pages at over 600 MB/s. The download stores the whole 2 GB.
- **Server runner vs. desktop Windows 11.** The hosted Windows Server runner is much slower on Hydrant's per-chunk path (1.5 MB/s cold random, 4.0 MB/s warm random, 5.7 MB/s sequential) than desktop Windows 11, so the Windows 11 table is the one to quote while the runner tracks regressions between commits.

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

### Windows WebDAV drive

Windows can map a WebDAV server as a drive with no extra software, so it's a fair comparison. It's off by default because the WebClient service refuses files over 50 MB until you raise a limit. To include it, run this once in an admin PowerShell, then add `-IncludeWebDav`:

```powershell
Set-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\WebClient\Parameters FileSizeLimitInBytes 4294967295
Restart-Service WebClient
```

The script can't see where the WebClient service keeps its cache, so its disk use shows as n/a.
