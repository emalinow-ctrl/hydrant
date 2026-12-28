# Hydrant roadmap

Where Hydrant is going, and how you can help get it there.

The long-term goal is simple to say: **any file, anywhere, should open on your machine as if it were local, and only the bytes you touch should ever move.** Windows is where Hydrant starts, because its Cloud Files API makes this possible today. The phases below go from "easier to try" all the way to "works on every OS and writes back too".

These are plans, not promises. Order and scope will change as people use Hydrant and tell us what matters. If you want to take a piece, comment on its issue (or open one that names the piece) so two people don't build the same thing.

**How to read each piece:**

- **Size:** S is an evening or two, M is a weekend or a week of evenings, L is a few weeks.
- **Good first issue:** no Windows kernel knowledge needed. Most of these are C#, docs or CI.
- **Needs Windows:** you'll want a Windows 10 or 11 machine to test it, beyond what CI does for you.

---

## Already shipped

| Version | What it added |
|---|---|
| 0.1 | The core engine: exact 4 KB range hydration, partial cancels, worker fault isolation, live `cldflt.sys` CI |
| 0.2 | Remote `.zip`, HuggingFace and HTTP range mounts; pooled, low-allocation hot path; benchmarks; the Field Guide |
| 0.3 | Encrypted containers and signatures using post-quantum algorithms; Merkle trees |
| 0.4 | Lazy directory trees, S3-compatible mounts, a local block cache, remote format inspection |
| 0.5 | Live terminal heatmap, OpenTelemetry metrics, adaptive prefetch, the `Hydrant.CfApi` package |
| 0.6 | Kernel-enforced data validation and a live tamper test |
| 0.7 | Multi-mount daemon, named-pipe control, Windows service, quota-based eviction |

---

## Up next: Speed

*Goal: Hydrant reads remote files considerably faster than `rclone mount` or any other tool in [BENCHMARKS.md](BENCHMARKS.md), on the same machine and the same workload.*

Today it isn't. The first measured run (GitHub's Windows Server runner, December 28, 2026) shows Hydrant making the file available sooner than rclone, then reading it far more slowly. Each 64 KB read costs Hydrant about 15 to 45 ms, against 2 to 6 ms for rclone, and that gap matters more than anything else on this roadmap.

| Measure | rclone's best (measured) | Hydrant now (measured) | Goal |
|---|---:|---:|---:|
| Ready | 157 ms | 77 ms | stay under 100 ms |
| First 64 KB | 3.9 ms | 12.5 ms | under 2 ms |
| Random reads, cold | 33.6 MB/s | 1.5 MB/s | 70 MB/s or more |
| Random reads, warm | 89.5 MB/s | 4.0 MB/s | 180 MB/s or more |
| Sequential | 930.6 MB/s | 5.7 MB/s | 1,900 MB/s or more |
| Disk used after the run | 259 MB | 267 MB | no more than the bytes read |

The goals are about twice rclone's best number for each measure. They're targets, not results. A goal counts as met only when the [Benchmark workflow](.github/workflows/bench.yml) and a Windows 11 run both show it, and BENCHMARKS.md is updated with those runs.

| Piece | Size | Moves | How the benchmark shows it |
|---|---|---|---|
| Find where the time per read goes: timestamp each step from the kernel callback to the queue, the HTTP request, the first byte back, the transfer to Windows and the acknowledgement, and print the breakdown with `--trace-timing` | M | First 64 KB, every read measure | The breakdown names the slow step. Fixing it should take First 64 KB from 12.5 ms toward 2 ms. **Needs Windows** |
| Fix warm reads: once a range is on disk, reading it again shouldn't reach Hydrant at all. Check that hydrated ranges are marked in sync and aren't fetched twice | M | Random warm | Warm reads approach local disk speed and beat rclone's 89.5 MB/s. **Needs Windows** |
| Let one file have several transfers in flight. Today each file has a single worker that moves one chunk at a time, which fixed an ordering bug but serialises everything. Keep the ordering guarantee and the torture tests while allowing parallel chunks | L | Random cold, sequential | Random cold climbs past rclone's 33.6 MB/s. The 64-reader torture run still ends with 0 mismatched files |
| Adaptive chunk size: keep 64 KB for random reads, grow to 1 to 8 MB when a program reads in order | M | Sequential | Sequential moves from 5.7 MB/s toward rclone's 930 MB/s and past it |
| Read-ahead on by default for sequential readers, using the existing adaptive prefetcher (today it's opt-in with `--prefetch`) | S | Sequential, First 64 KB after a seek | Sequential improves with no extra flags. Random reads don't get slower. **Good first issue** |
| Split large chunks into parallel HTTP range requests | M | Sequential on slow links | Sequential holds up in the high-latency benchmark mode below |
| Connection reuse and HTTP/2: tune the HTTP handler so every range request reuses a warm connection, with HTTP/2 multiplexing where the server supports it | S | First 64 KB, random cold | Per-read time drops, most visibly with the latency mode on. **Good first issue** |
| Local block cache on by default, so a remount or a dehydrate doesn't fetch the same bytes again | S | A new "warm after remount" step | The new step runs at local disk speed. Disk use stays within the `--max-local-gb` limit |
| Zero-copy transfers: read HTTP bodies straight into pooled, pinned buffers that go to Windows without extra copies | M | Sequential, CPU per MB | Higher sequential speed and lower CPU time per MB in the benchmark output |
| Lower callback overhead: measure a 64 KB transfer from an in-memory store, with no network, and cut it down | M | Every read measure | A new microbenchmark shows the cost of the Windows round trip alone, under 0.5 ms per 64 KB |
| Add a high-latency mode to the benchmark (for example 20 ms added by a small local proxy) and a multi-reader mode | S | Realism | Results that look like a real network, not just localhost. **Good first issue** |
| Fail CI when a pull request makes the benchmark more than 20% slower than main | S | Keeping the gains | Speed regressions show up in review, like failing tests. **Good first issue** |

---

## Phase 1: Easy to try, easy to join

*Goal: someone who lands on the repo can run Hydrant in two minutes and send a first pull request in an evening.*

| Piece | Size | Notes |
|---|---|---|
| Install with WinGet (`winget install hydrant`) | M | Manifest plus a release step. **Good first issue** |
| Publish `Hydrant.CfApi` to nuget.org from the release workflow | S | Needs a maintainer-held API key. **Good first issue** |
| `hydrant doctor`: checks NTFS, Windows version, Developer Mode and Explorer integration, and says what to fix | M | **Good first issue**, Needs Windows |
| Friendlier errors: turn common `HRESULT`s into one plain sentence and a link to the Field Guide | S | **Good first issue** |
| Sample configs for `hydrant daemon` (`mounts.json`) for common setups | S | **Good first issue** |
| A short "your first provider" tutorial using `Hydrant.CfApi` | M | **Good first issue** |
| Issue and pull request templates, labels that match this roadmap | S | **Good first issue** |
| A docs site (GitHub Pages) built from `docs/` | M | **Good first issue** |

---

## Phase 2: Mount everything

*Goal: if your data lives somewhere, Hydrant can mount it.*

| Piece | Size | Notes |
|---|---|---|
| Azure Blob Storage (`mount-az`), no SDK, signed requests | M | Follows the shape of `mount-s3` |
| Google Cloud Storage (`mount-gcs`) | M | Same pattern |
| Container image layers from GHCR or Docker Hub (`mount-oci`) | L | Browse an image's files without Docker |
| GitHub repositories and Git LFS objects (`mount-gh`) | L | Instant read-only checkouts of huge repos |
| `.7z` and `.iso` archives | M each | Random access inside the archive, like `mount-zip` |
| WebDAV and SFTP servers | M each | Covers a lot of home and office NAS setups |
| Kaggle and other dataset hubs | S each | Thin wrappers over `mount-http`. **Good first issue** |
| Mount presets: short names for well-known public models, such as `hydrant mount-hf gpt2` | S | **Good first issue** |

---

## Phase 3: Faster and smarter

*Goal: Hydrant feels like a local disk, even over a slow link.*

| Piece | Size | Notes |
|---|---|---|
| Format-aware prefetch: read a `.safetensors` or `.parquet` header and fetch what's needed next | M | Builds on `inspect-remote` and the adaptive prefetcher |
| Bandwidth limits per mount (`--max-mbps`) | S | Token bucket in the HTTP layer |
| Content-defined chunking (FastCDC) so new versions of a big file reuse blocks you already have | L | Huge win for model checkpoints and VM images |
| Share the local block cache across mounts and users on one machine | M | |
| A LAN peer cache: machines on one network share verified blocks instead of downloading twice | L | Merkle verification makes untrusted peers safe |
| Zero-copy local hydration with ReFS block cloning on Dev Drives | M | Needs Windows |
| A Windows Performance Recorder profile (`hydrant.wprp`) for kernel-level traces | S | Needs Windows |
| More tools in [BENCHMARKS.md](BENCHMARKS.md): WebDAV is in, next are other WinFsp-based mounters and SMB shares | S each | Same file, same reads, every byte checked. **Good first issue** |

---

## Phase 4: Trust and safety

*Goal: you can rely on Hydrant for data that matters.*

| Piece | Size | Notes |
|---|---|---|
| An outside review of the cryptography and the file formats | L | The biggest single step to taking "experimental" off the encrypted modes |
| Fuzzing in CI for every parser: ZIP64, tar, S3 XML, containers, manifests | M | **Good first issue** for the harness itself |
| Hash-based signatures (SLH-DSA) as an option beside ML-DSA | M | |
| Keys protected by the TPM or Windows Hello | L | Needs Windows |
| Signed releases and a software bill of materials | S | **Good first issue** |
| A threat model document: what Hydrant protects against, and what it doesn't | M | **Good first issue** |

---

## Phase 5: Beyond read-only

*Goal: Hydrant becomes a real sync engine, not just a reader.*

This is the hardest phase, and it should start with design notes and a prototype, not a big pull request.

| Piece | Size | Notes |
|---|---|---|
| Design doc: write-back, conflicts and offline edits | M | Discussion first. **Good first issue** for anyone who has used sync tools a lot |
| Write-back to S3-compatible storage for new and changed files | L | Needs Windows |
| Conflict handling that keeps both copies and tells the user | L | Needs Windows |
| Explorer polish: thumbnails, custom states, "Always keep on this device" | M | Needs Windows |

---

## Phase 6: Every operating system

*Goal: the same core, on Linux and macOS.*

`Hydrant.Core` already builds and tests on Linux. Each OS has its own way to do on-demand files, so each gets its own thin front end over the shared engine.

| Piece | Size | Notes |
|---|---|---|
| Split the shared engine from the Windows host so other hosts can use it | M | Mostly moving code and interfaces |
| Linux: a FUSE front end | L | |
| macOS: a File Provider extension | L | |
| One set of cross-platform tests that every front end must pass | M | |

---

## Ideas we haven't sized yet

Bring your own. Some we've talked about:

- Mount a database backup and query it without restoring it.
- Stream game or app assets on demand from a CDN.
- A browser-facing view of what's hydrated, live, for demos and teaching.

If you have an idea that fits the goal at the top of this page, open an issue and describe the problem it solves.
