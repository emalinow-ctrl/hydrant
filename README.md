<div align="center">

<img src="docs/brand/hydrant.svg" width="96" alt="Hydrant logo">

<h1>Hydrant</h1>

<p><strong>Open a 40 GB file on Windows and only download the part you actually read.</strong></p>

<p>
  <a href="https://github.com/emalinow-ctrl/hydrant/actions/workflows/ci.yml"><img src="https://github.com/emalinow-ctrl/hydrant/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="License: MIT"></a>
  <a href="https://github.com/emalinow-ctrl/hydrant/releases"><img src="https://img.shields.io/github/v/release/emalinow-ctrl/hydrant" alt="Latest release"></a>
  <a href="https://dotnet.microsoft.com/"><img src="https://img.shields.io/badge/.NET-11-512BD4" alt=".NET 11"></a>
</p>

<p>
  <img src="docs/demo.gif" alt="Hydrant demo on Windows 11: 64 KB range hydration on a 2 GB file, instant dehydration, and 64-reader cancel torture test with 0 SHA-256 mismatches">
</p>

</div>

<sub>Watch the [60 fps version](docs/demo.mp4).</sub>

## What Hydrant does

Hydrant makes files stored online, such as an Amazon S3 bucket, a Hugging Face AI model or a big file on a website, show up as a normal folder in File Explorer on Windows. You can open them in any program straight away. Hydrant fetches only the parts a program actually reads, instead of downloading everything first.

**Who it's for:** anyone on Windows who works with large files kept online: AI models and datasets, video, disk images, archives and backups in S3 or similar storage. You don't need to know how to program to use it.

## Quick start

You need Windows 10 (version 1709 or later) or Windows 11.

1. **Download:** get `hydrant-v0.10.0-win-x64.zip` from [Releases](https://github.com/emalinow-ctrl/hydrant/releases/latest) (or the `win-arm64` one for an Arm PC) and unzip it into a folder.
2. **Open a terminal there:** in File Explorer, right-click inside that folder and pick **Open in Terminal**.
3. **Mount something**, for example a public AI model, then open `C:\Models\gpt2` in File Explorer:

   ```powershell
   .\hydrant.exe mount-hf openai-community/gpt2 C:\Models\gpt2
   ```

   Press Ctrl+C in the terminal to stop, then run `.\hydrant.exe unmount C:\Models\gpt2`. Run `.\hydrant.exe doctor` if something doesn't work; it checks your PC and says what to fix.

For an S3 bucket, the command is `.\hydrant.exe mount-s3 <endpointUrl> <bucket> <folder>`, with your keys passed as `--access-key` and `--secret-key`. [What you can mount](#what-you-can-mount) lists every kind of source.

## How fast is it, in plain words

These are measured on one Windows 11 PC on January 1, 2027, against rclone, the most common free tool for this, with Microsoft Defender's scanning turned off ([BENCHMARKS.md](BENCHMARKS.md), "Read rerun against rclone"):

- **Ready to use:** a mounted file can be opened after 63 ms, against 201 to 245 ms for rclone.
- **Jumping around inside a big file** (like scrubbing through a video or loading parts of an AI model): 87.7 MB/s the first time and 783 MB/s the second, against 34.0 and 35.5 MB/s for rclone without its cache.
- **Reading straight through:** 1,393 MB/s, about the same as rclone with its full cache (1,379) and almost twice rclone without it (754).
- **Several files at once:** 2,518 MB/s, against 2,044 for rclone, using 53 MB of memory.
- **Disk space:** with `--streaming`, nothing is kept on disk.

rclone still wins some cases, and [BENCHMARKS.md](BENCHMARKS.md) lists them.

**Good to know:** with Microsoft Defender's real-time scanning on, which is the Windows default, opening a file downloads all of it, so these speeds apply to folders Defender doesn't scan. `hydrant doctor` tells you whether that applies to you. Mounting works on Windows only. [Honest limits](#honest-limits) has the details.

---

## For developers

Hydrant is written in C# on .NET 11 and compiled ahead of time with NativeAOT. The result is a single native `hydrant.exe` for x64 or Arm64 that runs without .NET installed and calls the Windows Cloud Files API directly, with no reflection and no runtime code generation. You don't need .NET installed to run it.

Hydrant puts remote files into a normal Windows folder. A HuggingFace model, a giant `.zip` on a web server, an S3 bucket: they all show up in Explorer right away, at full size, using no disk space. When a program reads 64 KB from the middle of a 40 GB file, Hydrant fetches those 64 KB, and nothing else.

It uses the same part of Windows that OneDrive uses for "Files On-Demand". It's one small `hydrant.exe` with no installer and no dependencies.


---

### Why this is a big deal

Windows has had a built-in way to do this since 2017: the **Cloud Files API** and its kernel driver, `cldflt.sys`. It's how OneDrive keeps your files "in the cloud" until you open them. But almost nobody outside Microsoft builds on it, because the hard parts aren't written down anywhere:

- Every transfer has to line up on 4 KB boundaries, except at the very end of a file. Get it wrong and the kernel just says "invalid request".
- When several programs read the same file and one gives up halfway, Windows cancels *part* of a request. A simple provider then throws away bytes the other programs still need, or hangs.
- Some pointers the kernel hands you go stale the moment your callback returns. Use one later and your process crashes.

Hydrant learned those rules the hard way, by running against the real `cldflt.sys` on every push, and wrote them down in [the `cldflt.sys` Field Guide](docs/cldflt-field-guide.md). What you get:

- **Mount, don't download.** Model weights, datasets, VM images and archives are usable in seconds, from any Windows program, with no special client.
- **Exact byte ranges.** Many readers on one file, with random cancels, and every file still matches byte for byte (SHA-256) at the end.
- **Verified data.** Optional Merkle-tree checks run at the kernel's own validation step, so a tampered 64 KB block is rejected before a program reads it.
- **Reusable code.** The interop layer ships as its own package (`Hydrant.CfApi`, attached to each release), so you can build your own provider on it.

---

### Try it in two minutes

You need Windows 10 (version 1709 or later) or Windows 11, on an NTFS drive.

1. Download `hydrant-<version>-win-x64.exe` (or `win-arm64`) from [Releases](https://github.com/emalinow-ctrl/hydrant/releases) and rename it `hydrant.exe`.
2. Mount something:

```powershell
# A HuggingFace model, file by file, without downloading it
.\hydrant.exe mount-hf openai-community/gpt2 C:\Models\gpt2 --streaming --drive-letter H:

# A Google Drive folder or root via Drive API v3 (OAuth2 device flow)
.\hydrant.exe mount-gdrive root C:\Cloud\GDrive --streaming --cache-dir C:\Cache\hydrant --dedup

# A remote .zip: only its table of contents is fetched up front
.\hydrant.exe mount-zip https://example.com/datasets/archive.zip C:\Archive

# Any web file that supports range requests (HTTP/1.1 raw, HTTP/2, or HTTP/3 QUIC)
.\hydrant.exe mount-http https://example.com/weights/shard-00.safetensors C:\Weights
```

3. Open the folder in Explorer, or read a file from any program. Run `.\hydrant.exe status <file>` to see how much is really on disk.
4. Press Ctrl+C to stop, then run `.\hydrant.exe unmount <folder>` to clean up.

Want to see it under stress? The [60-second demo](docs/demo-script.md) mounts 10,000 files, scrubs into the middle of a 2 GB file, frees up space and runs a 64-reader torture test.

---

### How fast is it?

[BENCHMARKS.md](BENCHMARKS.md) compares Hydrant with `rclone mount` (`--vfs-cache-mode off` and `full`) and with downloading the file first, reading the same 2 GB file the same way, with every byte SHA-256 checked.

On one Windows 11 desktop (`AMD Ryzen 7 5800X3D`, pure `.NET 11` NativeAOT, zero external NuGet dependencies), Hydrant beats both `rclone` modes on ready time, cold random, warm random, 4K cloud video scrubbing, RAM, and CPU. These comparisons cover `rclone mount` and downloading first with `curl.exe` only; other mount tools such as RaiDrive, Mountain Duck, WebDrive and GeeseFS haven't been measured. On GitHub's hosted Windows Server runner Hydrant is currently much slower than rclone (see [BENCHMARKS.md](BENCHMARKS.md#githubs-windows-server-runner)).

These Windows 11 numbers, including the simulated WAN results below, are for mounts that Microsoft Defender wasn't scanning. With Defender's real-time protection on, which is the Windows default, opening a file downloads all of it and keeps it on disk, even with `--streaming`. See [With Microsoft Defender on](BENCHMARKS.md#with-microsoft-defender-on-december-31-2026) for measurements.

| Tool | Ready (ms) | First 64 KB (ms) | Random cold (MB/s) | Random warm (MB/s) | Sequential (MB/s) | Disk used (MB) |
|---|---:|---:|---:|---:|---:|---:|
| **Hydrant 0.9.0 (`--policy partial --streaming`)** | **73** | 8.2 | **74.2** | **604.7** | **925.1** | **0** |
| **Hydrant 0.8.0 (`--policy progressive --streaming`)** | **49** | 9.0 | **96.6** | **625.1** | **1,558.7** | **0** |
| `rclone`, no cache (`WinFsp`) | 139 | 3.2 | 22.8 | 25.4 | 550.5 | 0 |
| `rclone`, full cache (`WinFsp`) | 193 | 2.9 | 13.3 | 179.4 | 751.8 | 575.1 |
| Download first (`curl.exe`) | 4,579 | 0.2 | 946.8 | 2,255.3 | 6,699.8 | 2,048 |

*We didn't bother putting OneDrive in the table: on current Windows, benchmarking OneDrive's sync client against Hydrant and rclone would be less of a comparison and more of a wellness check.*

On a simulated 40 ms cloud WAN link, Hydrant streams 1 GB 4K MP4 video at **`72.8 ms` TTFF**, **`43.5 / 44.4 ms` Scrub P50/P95**, **`354.4 MB/s` sustained 4K playback with 0 stalls**, **`24.4 MB` Peak RAM** (10× less than `rclone-full`), and **`109 ms` CPU**. With a warm sparse NVMe cache (`--cache-dir --dedup`), FastCDC deduplication reuses **94.2%** of chunks across shifted checkpoint versions at **`629.1 MB/s`** warm read. You can run the exact same suites on your own PC (`compare.ps1`, `suite.ps1`, `video-stream.ps1`, `cloud-matrix.ps1`); see [BENCHMARKS.md](BENCHMARKS.md) and the [performance write-up](docs/posts/beating-rclone-and-fixing-cldflt.md).

---

### What you can mount

| Source | Command | What's fetched up front |
|---|---|---|
| Local test store | `mount` | Nothing |
| Any URL with HTTP range support | `mount-http` | File sizes |
| HuggingFace model or dataset | `mount-hf` | The file list |
| Google Drive folder or root | `mount-gdrive` | File list via Drive API v3 (OAuth2 device flow or token) |
| Remote `.zip` / ZIP64 | `mount-zip` | The archive's index, about 65 KB |
| `.tar`, local or remote | `mount-tar` | Headers |
| S3, Cloudflare R2, MinIO | `mount-s3` | The object list |
| Encrypted Hydrant container | `mount-pq` | The container header |

Several mounts can run in one background process (`hydrant daemon`), and Hydrant can also run as a Windows service. Run `hydrant.exe` with no arguments for every command.

---

### How it's tested

Every push runs on Linux and Windows in GitHub Actions:

- **148** unit, property, and security tests (including SSRF, path traversal, ZIP bomb, DPAPI, and FastCDC dedup coverage), plus a 64-reader stress suite that runs five times on each OS with injected disk and network errors.
- Live jobs that mount real sync roots against `cldflt.sys` on a Windows runner and check every byte: a 64-reader torture run with cancels and dehydration, an exact-range check, a remote `.zip` mount, a lazy directory tree, and a tamper test for verified data.
- A C++ program built against the real Windows SDK header that must agree with Hydrant's struct layouts byte for byte.

---

### Honest limits

- **Two-way sync is new and S3-only.** `hydrant sync` keeps a plain folder and an S3 prefix in sync both ways, and `mount-s3 --sync` uploads saved files from a mounted bucket when they are closed. Neither overwrites a version it hasn't seen. Other backends can't be written to yet.
- **Windows only** for mounting. The core logic and its tests also run on Linux.
- **Odd-offset reads and the default policy.** Stock Windows `cldflt.sys` fails ordinary reads at offsets that aren't a multiple of 4 with Win32 error `327` or `379` under the on-demand policies (`partial`, `progressive`) once part of a file is on disk, and on the GitHub Windows runner it also returns zeros in place of real bytes for some of those reads. So Hydrant's default, `--policy auto`, uses `full` hydration unless the experimental [`drivers/hydrantflt`](drivers/hydrantflt) minifilter is running, in which case it uses `partial`. `full` is safe for any reader, but the first read of a file waits for the whole file (about 8 to 12 s for 1 GiB on the runner, against about 12 ms with `partial`). Pass `--policy partial` yourself when every reader uses 4-byte-aligned offsets, as media players, `mmap` and tensor loaders do; Hydrant prints a warning when you do it without the filter. `hydrant doctor` says which policy `auto` will pick. The [Field Guide](docs/cldflt-field-guide.md), the C++ repro ([`repros/msft-cldflt-327`](repros/msft-cldflt-327)) and [`scripts/odd-offset-check.ps1`](scripts/odd-offset-check.ps1) show the details.
- **Microsoft Defender changes what an open costs.** The Windows 11 numbers above are for mounts Defender wasn't scanning. With its real-time protection on (the Windows default), opening a file downloads all of it and keeps it on disk, under every policy and with `--streaming` too. Excluding the mount folder avoids that, but its files are then not scanned, and under `partial` or `progressive` the odd-offset problem above shows up again. Only an administrator can read Defender's exclusions, so without admin rights pass `--force-streaming` instead of `--streaming` to stream from an excluded folder; in a scanned folder, that option can make opens hang for 60 seconds or more. [BENCHMARKS.md](BENCHMARKS.md#with-microsoft-defender-on-december-31-2026) has the details.
- **Mounts can't be read from SSH key logons or S4U scheduled tasks** (tasks that run without a stored password). Reads there fail with Win32 error `395`, "Access to the cloud file is denied". The same reads work from a desktop session.
- **The cryptography hasn't been independently reviewed.** It uses the standard algorithms built into .NET, but treat the encrypted and signed modes as experimental until someone outside the project has checked them.

---

### Get involved

Hydrant is young, and there's room to help at every level, from fixing a sentence in the Field Guide to building a whole new kind of mount.

- **See what's planned:** the [roadmap](ROADMAP.md) splits big ideas into pieces you can pick up in an evening or a weekend. Pieces marked **good first issue** need no Windows kernel knowledge.
- **Read the guide:** [CONTRIBUTING.md](CONTRIBUTING.md) covers building, testing and sending a pull request.
- **Ask or suggest:** open an [issue](https://github.com/emalinow-ctrl/hydrant/issues). Questions are welcome, especially "why does Windows do that?"
- **Go deeper:** [How Hydrant works](docs/how-it-works.md) has the architecture, benchmarks and kernel details. Read the engineering posts: [1,515 MB/s in .NET 11 & fixing `cldflt.sys` Error 327](docs/posts/beating-rclone-and-fixing-cldflt.md) and [worker crash & `cldflt.sys` lessons](docs/posts/worker-crash-and-cldflt-lessons.md).

Release notes for every version are in [docs/release-notes](docs/release-notes). Hydrant is [MIT licensed](LICENSE).
