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

Pending. These results need a run on a Windows 11 PC. See [Run it yourself](#run-it-yourself).

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| Hydrant | | | | | | |
| rclone, no cache | | | | | | |
| rclone, full cache | | | | | | |
| Download first | | | | | | |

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

- **Hydrant is ready the fastest.** The file appears in 77 ms, about three times sooner than either rclone mount, and the download takes over 8 seconds before the first byte.
- **Hydrant reads are much slower than rclone's.** Each 64 KB read takes about 15 to 45 ms, where rclone takes 2 to 6 ms. Sequential reads run at about 6 MB/s, against more than 500 MB/s for rclone. The bytes are always correct, but closing this gap is first on the [roadmap](ROADMAP.md#up-next-speed).
- **Disk use is the same for Hydrant and rclone's full cache.** Both store only the parts that were read, about 260 MB here. rclone with no cache stores nothing but rereads everything. The download stores the whole 2 GB.
- **Warm reads are where caching pays.** rclone's full cache and the local download are fastest the second time. Once data is on disk, Hydrant's warm reads would be expected to run near local disk speed, so the low warm number points to the same problem.

Runner results are useful for spotting changes between commits. They aren't a stand-in for a desktop PC, so the Windows 11 table is the one to quote.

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
