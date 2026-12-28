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

Measured on December 28, 2026: Microsoft Windows 11 Pro (10.0.26200), AMD Ryzen 7 5800X3D 8-Core Processor, 32 GB of memory, Hydrant 0.7.0 (Steps 1–5 on `docs/benchmarks`), rclone v1.76.1. Every tool returned the correct bytes.

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant (`--policy progressive --http-client raw --streaming`) | **63** | **1.6** | **91.3** | **1,354.2** | **699.4** | **0** |
| Hydrant (`--policy partial --http-client raw --streaming`) | 75 | 7.7 | 88.7 | 716.2 | 617.4 | 0 |
| Hydrant (Step 4b `--http-client raw` + POH + Speed AOT) | 73 | 7.8 | 28.5 | 102.6 | 379.8 | 267 |
| Hydrant (Step 4a `--http-client raw`) | 62 | 8.5 | 29.5 | 167.7 | 355.3 | 267 |
| Hydrant (Step 1+2 `SocketsHttpHandler`) | 69 | 10.6 | 30.0 | 133.4 | 295.8 | 267 |
| Hydrant (baseline) | 98 | 15.9 | 19.4 | 142.8 | 39.1 | 267 |
| rclone, no cache | 167 | 2.0 | 31.2 | 35.6 | 769.0 | 0 |
| rclone, full cache | 162 | 1.6 | 16.2 | 253.7 | 1,298.2 | 138 |
| Download first | 3,680 | 0.2 | 1,055.0 | 3,269.7 | 7,960.4 | 2,048 |

#### Measured Latency Budget (Baseline vs. `--streaming --http-client raw` — `--trace-timing` on Windows 11)

Measured on the same Windows 11 Pro machine (`AMD Ryzen 7 5800X3D`), alongside the targets from [docs/performance-plan.md](docs/performance-plan.md):

| Hop | Target (ms) | Baseline P50 (ms) | Streaming P50 (ms) | Streaming P99 (ms) | Status |
|---|---:|---:|---:|---:|---|
| Recording demand and handing off (`demand_and_enqueue`) | 0.020 | 0.000 | **0.003** | **0.012** | **Under target** |
| Worker wake-up & chunk plan (`worker_wakeup`) | 0.050 | 0.000 | **0.000** | 0.478 | **Under target (inline fast path)** |
| HTTP request to first byte (`http_first_byte`) | 0.400 | 0.421 | **0.349** | 1.103 | **Under target (`--http-client raw`)** |
| Reading body (`body_read`) | 0.200 | 0.066 | 0.661 | 0.896 | ~600 KB average chunks (10× larger) |
| `CfExecute(TRANSFER_DATA)` (`cf_execute`) | 0.500 | 0.745 | **0.194** | 0.890 | **6.2× faster than persistent NTFS (`1.203 → 0.194 ms`)** |
| Post-transfer trace/console logging (`trace_overhead`) | 0.000 | 0.143 | **0.001** | **0.002** | **143× faster** |
| **Total inside Hydrant (`total_in_hydrant`)** | **< 2.000** | **1.450** | **1.237** | **2.246** | **Under target** |

- **Total managed allocations (`280 MB` workload):** dropped **89.5%** (`26.1 MB` → `13.7 MB` → `5.88 MB` → `3.97 MB` → **`2.75 MB`** with `--streaming --http-client raw` + POH `PinnedBufferPool`).
- **Hydrant CPU time per MB:** dropped **12–26×** (`12.162 ms/MB` → **`0.466–0.991 ms/MB`**).
- **`--streaming` vs. persistent NTFS:** Adding `--streaming` sets `CF_HYDRATION_POLICY_MODIFIER_STREAMING_ALLOWED` on the sync root so `cldflt.sys` streams hydrated pages directly into the Windows Cache Manager without synchronous NTFS sparse-extent writes on every `TRANSFER_DATA`. That drops `cf_execute` from `1.20 ms` to **`0.19 ms`**, keeps `0 MB` on disk (matching `rclone --vfs-cache-mode off`), and pushes random reads to **91.3 MB/s cold** (2.9× faster than `rclone-off`, 5.6× faster than `rclone-full`) and **1,354.2 MB/s warm** (5.3× faster than `rclone-full`). Without `--streaming`, hydrated ranges persist on NTFS across cache eviction (`267 MB` on disk, inspectable via `hydrant status <path> --ranges`).
- **WPR kernel correlation profile:** [`scripts/perf/hydrant.wprp`](scripts/perf/hydrant.wprp) captures `cldflt.sys`, CPU sampling, context switches, TCP/IP, `.NET 11` GC/ThreadPool/Http/Sockets, and `Hydrant-Provider` Event 8 hop timings in a single `.etl` trace.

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

- **Hydrant is ready the fastest.** The file appears in **63–75 ms** on Windows 11 (68–77 ms on Windows Server), more than twice as fast as either rclone mount, while downloading first takes 3.7–15.9 seconds before the first byte.
- **With `--streaming --http-client raw`, Hydrant beats both rclone modes on ready time, first read, and random reads.** On Windows 11, `--policy progressive --http-client raw --streaming` hits **1.6 ms** first 64 KB (tying `rclone-full` and beating `rclone-off`), **91.3 MB/s** cold random (2.9× faster than `rclone-off`, 5.6× faster than `rclone-full`), and **1,354.2 MB/s** warm random (5.3× faster than `rclone-full`). Sequential reads rose **17.9×** over baseline (`39.1 → 699.4 MB/s`), with the remaining gap to `rclone-full` (`1,298.2 MB/s`) next on the [roadmap](ROADMAP.md#up-next-speed).
- **Disk use matches the chosen persistence mode.** Without `--streaming`, Hydrant persists only hydrated ranges on NTFS (`~267 MB` for the 256 MB sequential + 200 × 64 KB random workload, inspectable with `hydrant status <path> --ranges`). With `--streaming`, Hydrant uses `0 MB` on disk like `rclone --vfs-cache-mode off` while letting the Windows Cache Manager serve hot pages at over 1.3 GB/s. The download stores the whole 2 GB.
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
