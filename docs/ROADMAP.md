# Hydrant Roadmap

Hydrant is a zero-dependency `.NET 11` NativeAOT Windows Cloud Files (`cfapi.h` / `cldflt.sys`) hydration engine built around kernel-boundary correctness, zero-allocation hot paths, instant remote mounting, and post-quantum cryptographic agility.

---

## Shipped Milestones

- **`v0.1.0`** — NativeAOT `cfapi.h` interop with byte-for-byte MSVC `<cfapi.h>` ABI proof, 4 KB/EOF `RangeMath`, `IntervalSet` + reference-counted unkeyed `CANCEL_FETCH_DATA` concurrency, worker fault isolation, `HydrantEventSource`, sparse MSIX + registry shell integration, and blocking 64-reader live `cldflt.sys` CI.
- **`v0.2.0`** — Instant remote `.zip`/`ZIP64` Central Directory mounts (`mount-zip`), HuggingFace Hub mounts (`mount-hf`), HTTP 206 Range mounts (`mount-http`), `ArrayPool<byte>` + `RandomAccess.Read` zero-chunk-alloc hot path (`-99.2%` per-read allocations), `BenchmarkDotNet` suite, and *The Unofficial `cldflt.sys` Field Guide*.

---

## `v1.0.0` Year-End Blitz (Active)

1. **Post-Quantum Zero-Trust & Crypto-Agile Merkle Range Verification**
   - Crypto-agile `FileIdentityCodec v2` (`SHA-256`, `SHA3-256`, `SHAKE256`, `SHA-512/256`).
   - 64 KB binary Merkle trees (`0x00` leaf / `0x01` internal domain separation) enabling cryptographic verification of single 64 KB range reads inside multi-GB files without full downloads, enforced at the `CF_CALLBACK_TYPE_VALIDATE_DATA` (`CF_OPERATION_TYPE_ACK_DATA`) kernel boundary.
   - Hybrid Post-Quantum Manifest Signing (**NIST FIPS 204 `ML-DSA-65` + `ECDSA P-384`**).
   - Post-Quantum Random-Access Encrypted Containers (`keygen-pq`, `pack-pq`, `mount-pq`) using **NIST FIPS 203 `ML-KEM-768` + `ECDH P-384`** key encapsulation, `HKDF`, and chunk-indexed **`AES-256-GCM`** over local files and `HTTP 206` endpoints ("Harvest-Now, Decrypt-Later" defense).
2. **Scale, Cloud Parity & Local NVMe Tiered Caching**
   - Lazy directory virtualization (`CF_CALLBACK_TYPE_FETCH_PLACEHOLDERS` + `CF_POPULATION_POLICY_PARTIAL`) for instant large-tree mounts.
   - Zero-SDK S3 / Cloudflare R2 / MinIO mounter (`mount-s3`) via pure NativeAOT AWS Signature V4 (`HMAC-SHA256` + `ListObjectsV2` + `HTTP 206`).
   - Persistent NVMe 64 KB block cache (`TieredCacheBlobStore`, `--cache-dir`) with LRU eviction + `AdaptivePrefetcher` for sequential/strided reads.
   - Remote `.tar`, `.safetensors`, and `.parquet` header/footer inspection & mounting (`mount-tar`, `inspect-remote`).
3. **Live ANSI Block-Heatmap TUI, OpenTelemetry & NuGet Library**
   - Zero-dependency ANSI VT100 terminal dashboard (`--tui`) visualizing 4 KB page hydration states, sub-range cancel bandwidth savings, PQ verification counts, and P50/P99 latency.
   - `System.Diagnostics.Metrics.Meter` (`Hydrant.Provider`) for OpenTelemetry, Prometheus, and `.NET Aspire`.
   - Packable `Hydrant.CfApi` (`Hydrant.Interop`) NuGet package with XML docs and deterministic builds.
4. **Production Daemon, Quota Eviction & Supply-Chain Hardening**
   - NativeAOT Win32 SCM service hosting (`hydrant service`) + named-pipe IPC (`\\.\pipe\hydrant-ctl`).
   - Automatic disk-quota dehydration on `NOTIFY_FILE_CLOSE_COMPLETION` (`--max-local-mb`).
   - Hostile-input fuzz/property chaos tests across ZIP64, PQ containers, Merkle proofs, S3 XML, and `FileIdentityCodec v2`, plus `WinGet` packaging.

---

## Future `v1.x+` Exploration & Contributor Ideas

- **OCI / Docker Layer Mounter (`mount-oci`):** Mount container image layers directly from `ghcr.io` / Docker Hub without Docker Desktop.
- **Git / Git-LFS Tree Mounter (`mount-gh`):** Instant read-only monorepo checkouts via GitHub Trees API + HTTP Range.
- **Content-Defined Chunking (FastCDC / Gear Hash):** Cross-version block deduplication across shifted VM images and model checkpoints.
- **LAN Peer-to-Peer Swarm Cache (QUIC + mDNS):** Share Merkle-verified 64 KB blocks across teammates/runners at 10 Gbps LAN speed.
- **TPM 2.0 / Windows Hello PQ Key Protection:** Hardware-bound key decapsulation via CNG / DPAPI-NG.
- **Stateless Hash-Based Signatures (`SLH-DSA` / FIPS 205 SPHINCS+):** Pure hash-based signature option with zero lattice assumptions.
- **Azure Blob & GCS Native Mounts (`mount-az`, `mount-gcs`):** Zero-SDK multi-cloud parity.
- **Windows Dev Drive (`ReFS`) Block-Cloning (`FSCTL_DUPLICATE_EXTENTS_TO_FILE`):** Zero-copy local block hydration.
- **Token-Bucket Bandwidth QoS (`--max-mbps`) & WPR/WPA Kernel Trace Profile (`hydrant.wprp`).**
