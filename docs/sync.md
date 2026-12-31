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

Large files go up in parts of at least 8 MiB, several at a time. If Hydrant stops mid-upload, the next round
sends only the missing parts, as long as the file hasn't changed since.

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
- Remote changes are checked every `--sync-interval` seconds (30 by default).
- Placeholders you haven't changed are never downloaded or uploaded: Cloud Files reports them as unmodified
  copies of the remote, and sync adopts them as they are.
- Conflicts work as above; the sync pipe is `--sync-pipe` (`hydrant-sync` by default).

## Not yet

- A file that changed remotely is downloaded in full to replace its placeholder, instead of turning into a
  new placeholder that hydrates on demand.
- A file uploaded from a mount stays marked as "sync pending" in Explorer, because its placeholder is not yet
  updated to the new remote version. Its content is synced; the mark is cosmetic.
- S3 only. Other backends get write support in later phases.
