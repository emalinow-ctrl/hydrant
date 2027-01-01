# Two-way sync with S3

`hydrant sync` keeps a folder on this machine and a prefix in an S3 bucket in step, in both directions.
It works with AWS S3 and with S3-compatible servers that honour conditional writes.

```
hydrant sync D:\Projects https://s3.us-east-1.amazonaws.com my-bucket --prefix projects/ --journal D:\HydrantState\projects
```

Credentials come from `--access-key`/`--secret-key` or `AWS_ACCESS_KEY_ID`/`AWS_SECRET_ACCESS_KEY`
(and `AWS_SESSION_TOKEN`). The journal folder must be outside the synced folder; it is created private to you.

Add `--once` to run a single round and exit (useful in scripts and benchmarks), or leave it off to keep syncing
every `--interval` seconds (30 by default) with a file watcher recording changes in between.

## What a round does

1. **Pull.** Lists the prefix and compares each object with the last version both sides agreed on.
   New and changed remote files are downloaded beside their target and moved into place only if the local
   file still matches what was last agreed. A file deleted on the remote is deleted here only if it is unchanged.
2. **Push.** Replays the journal to find what changed here, then uploads, renames (a server-side copy) or
   deletes on the remote. Every write is conditional on the version Hydrant last saw.

At start the folder is compared with the last sync, so changes made while Hydrant was not running are sent too,
deletes included. A file counts as deleted only when Windows says it is not there; one in a folder that cannot be read is
reported as a failure. If the whole folder is missing or has no files, for example because its drive is not
mounted, sync stops instead of deleting everything from the bucket. Pass `--allow-empty` if you did delete every file.

Large files go up in parts of at least 8 MiB, several at a time. If Hydrant stops mid-upload, the next round sends only
the missing parts. It starts over if the file changed since, here or on the server, or if the server dropped the parts.

If a file was edited here and deleted on the remote, the edit is kept and uploaded again.

## Conflicts

When a file changed on both sides, Hydrant keeps both. Your version moves to
`name.conflict-<device>-<UTC>.ext`, here and on the remote, and the other version keeps the original name.
Nothing is overwritten that Hydrant hasn't seen.

```
hydrant conflicts                      # list open conflicts
hydrant conflicts keep-local  <id>     # your version wins; the conflict copy goes
hydrant conflicts keep-remote <id>     # the other version wins; your copy goes
hydrant conflicts keep-both   <id>     # keep both files and stop listing it
```

These talk to the running sync over its pipe (`--pipe hydrant-sync` by default). While sync is stopped, pass
`--journal DIR --root DIR` instead.

`hydrant subscribe` prints one JSON line per event (uploaded, pulled, renamed, deleted, conflict, failed) as it
happens.

## Write-back on a mounted bucket

`mount-s3 --sync --journal DIR` runs the same engine on a mounted sync root:

```
hydrant mount-s3 https://s3.us-east-1.amazonaws.com my-bucket D:\Bucket --prefix team/ --journal D:\HydrantState\team --sync
```

- A file you save is uploaded when it is closed, about a second later (saves close together go in one round).
  The upload is conditional on the version the file was based on, so a newer remote version is never replaced.
  Then the file is marked in sync in Explorer. If it was edited again meanwhile, it stays pending and uploads again.
- Remote changes are checked every `--sync-interval` seconds (30 by default). A changed or new remote file becomes a
  placeholder of that version and downloads when something reads it.
- A file that is open when its remote copy changes is left alone until a round after it is closed. If it was edited,
  both versions are kept.
- Placeholders you haven't changed are never downloaded or uploaded: Cloud Files reports them as unmodified
  copies of the remote, and sync adopts them as they are.
- Files edited or created while the mount was stopped are uploaded when it starts. A file deleted meanwhile comes back
  as a placeholder; delete it while mounted to delete it from the bucket.
- Conflicts work as above; the sync pipe is `--sync-pipe` (`hydrant-sync` by default).

## How a mounted file is changed safely

Both placeholder updates use an exclusive handle, which Windows refuses while any program has the file open or mapped.
On that handle Hydrant checks that the file is still the one it decided about:

| Step | Must hold | Otherwise |
|---|---|---|
| Replace with a placeholder of the new version | Same size and time as last agreed, in sync, no modified data | Left alone; an edit goes the conflict way |
| Mark in sync after an upload | Same size and time as uploaded, and the same USN (or the same SHA-256) | Stays pending; an edit uploads again |

## Not yet

- A remote file that became empty, or whose local copy is pinned ("Always keep on this device"), is downloaded instead of
  becoming a placeholder. The new copy of a pinned file does not keep a pin set on the file itself.
- A file edited within about a second of the first mount, before sync has recorded its version, ends up as a conflict copy
  beside the remote version. Nothing is lost.
- S3 only. Other backends get write support in later phases.
