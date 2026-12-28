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
| Published benchmarks against other ways of getting the same data (full download, `rclone mount`) | M | Honest numbers, reproducible scripts |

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
