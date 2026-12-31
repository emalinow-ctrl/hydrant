# Hydrant threat model

What Hydrant protects, who it protects it from, and where the gaps are. It covers the read-only mounts that ship today and the two-way sync now being built, because write-back changes what a bug or an attacker can do: until now the worst case was a wrong byte on screen, and with sync it is a wrong byte on the server.

This is a living document. Each new backend, parser or sync feature updates it before it merges.

## What Hydrant protects

| Asset | Where it lives | Why it matters |
|---|---|---|
| Remote data | The user's buckets, Drive folders, HTTP origins | With write-back, Hydrant can change or delete it |
| Credentials | OAuth refresh tokens (DPAPI-protected on disk), S3 keys (command line or environment), bearer tokens | Anyone holding them can read, and soon write, the remote |
| Post-quantum keys | `.hpq` key files | Decrypt and sign containers |
| Local files under the sync root | NTFS placeholders and hydrated data | User edits that are not yet uploaded exist only here |
| Sync journal | `sync-journal.log` per mount | Losing or forging records loses or invents changes |
| Local caches | Sparse NVMe cache, FastCDC chunk pack | A poisoned cache serves wrong bytes to every mount that shares it |

## Trust boundaries

1. **Kernel callback boundary.** `cldflt.sys` calls Hydrant's callbacks with file identities, paths and ranges. Hydrant trusts the kernel but not the file identity blob, which is data Hydrant wrote and a local user can tamper with.
2. **Network boundary.** Every byte from a remote server, CDN or redirect target is untrusted: headers, status lines, XML, JSON, archive structures and payloads.
3. **Archive and container boundary.** ZIP, TAR and `.hpq` structures are parsed from untrusted remote bytes.
4. **Control plane boundary.** `\\.\pipe\hydrant-ctl` takes JSON commands from local processes.
5. **Local disk boundary.** Cache files, the journal and token files can be changed by anything running as the same user.
6. **LAN peer boundary** (planned). Peers that serve chunks are untrusted.

## Attackers considered

| Attacker | Can | Cannot (assumed) |
|---|---|---|
| Malicious or compromised server | Send any bytes, headers and redirects; change content between requests | Run code on the user's machine |
| Network attacker | See and alter plain-HTTP traffic | Break TLS |
| Malicious archive author | Craft ZIP, TAR or `.hpq` files the user mounts | Control the server beyond that |
| Other local user (non-admin) | Open named pipes, read world-readable files | Act as the mount owner |
| Same-user malware | Everything the user can do | Nothing Hydrant can stop; out of scope |
| Malicious LAN peer (planned) | Serve any chunk bytes | Forge a chunk that matches a Merkle root |

Administrator or kernel-level attackers are out of scope.

## Threats and defences

| Threat | Defence today | Status |
|---|---|---|
| Path traversal from archive or manifest names (`..`, drive letters, UNC, NTFS streams, reserved device names, control and bidirectional characters) | `PathSecurity` validation on every relative path | In place, unit-tested |
| ZIP bomb or huge central directory | 64 MiB directory cap, 500,000 entry cap, ratio and post-EOF inflate checks in `RemoteZipBlobStore` | In place |
| Redirect to loopback, link-local metadata or private ranges; HTTPS to HTTP downgrade | `NetworkSecurity` redirect checks; bearer token dropped across origins | In place |
| Remote content changes during hydration | Strong ETag checked on every range; mismatch fails the read with NOT_IN_SYNC | In place |
| Tampered container or chunk | AES-256-GCM per chunk and ML-DSA signatures in `.hpq`; SHA-256 per chunk in the dedup pack; kernel-enforced data validation | In place |
| Token theft from disk | DPAPI encryption of Drive tokens | In place; TPM sealing planned (Phase 4) |
| Sync root placed on a system folder or volume root | `PathSecurity.ValidateSyncRootPath` and `CfSyncProvider` refuse volume roots, protected Windows folders and non-cloud reparse points | In place |
| Another local user drives the control pipe | Pipe created with `CurrentUserOnly` | In place |
| Oversized or never-ending control message | Requests capped at 64 KiB; a client has 5 seconds to send its line | In place |
| Silent overwrite of a newer remote version | Every remote write carries a precondition (`If-Match` or `If-None-Match: *`) on the request that makes it visible; a refusal keeps both copies as `name.conflict-<device>-<UTC>.ext`; `hydrant sync` refuses to start against a server that ignores the headers | In place for S3 (Phase 3) |
| Silent overwrite of a local edit by a pull | A local file is replaced or deleted only if it still matches the last agreed size and write time, checked again right before the change; otherwise both versions are kept | In place (Phase 3) |
| Other local users read the journal, which names every changed file | A journal folder Hydrant creates is private to its owner (protected ACL for the user and SYSTEM, or mode 0700) | In place |
| Lost local edits after a crash | Write-ahead journal with per-record CRC, flush before acknowledgement, torn-tail recovery | Journal in place (Phase 2.1); wired to changes in Phase 2.2 |
| Forged or edited journal records | CRC catches damage, not forgery: anything running as the user can write a valid record | **Accepted.** Same-user malware is out of scope; the journal never holds credentials |
| Upload resume token leaks | A token holds only the S3 upload id and the expected version; it is useless without the account's keys, and it is stored only in the private journal | In place |
| Changed payee or destination in remote metadata | Not applicable: Hydrant never moves money | — |
| Parser crash or hang on hostile input | Bounds checks and caps per parser; S3 XML read with DTDs off; seeded fuzzing of every parser in the test suite | In place |
| Poisoned shared cache | Chunks are addressed and checked by SHA-256 on read | In place |
| Malicious LAN peer | Chunks verified against the file's Merkle root before use | Planned (Phase 6) |

## Write-back rules

These hold for every backend that implements `IMutableBlobStore`:

1. No remote write without a precondition, except for an object Hydrant created in the same session.
2. A failed precondition goes to the conflict path. It is never retried as an unconditional write.
3. No change leaves the journal as done until the remote confirms it with a version Hydrant records.
4. A conflict keeps both versions. Hydrant never merges file contents.
5. Deletes need a matching base version. A remote file that changed since Hydrant last saw it is restored locally, not deleted.

## Fuzzing targets

Each parser gets a harness in `tests/` (never in `src/`, which stays free of packages):

- ZIP central directory and local headers, including ZIP64
- TAR headers, including PAX and GNU long names
- S3 `ListObjectsV2` XML
- HTTP status lines and headers in `RawHttpRangeClient`
- `.hpq` container headers
- Control plane JSON
- Sync journal records and chunk manifests
- Google Drive `changes.list` JSON (when it lands)

## Open items

- Validate every field of a control request before any write command exists.
- Review SFTP before it ships: an SSH stack written for Hydrant is the largest new attack surface on the roadmap.
