# Mount a Backblaze B2 bucket

This shows a Backblaze B2 bucket as a normal folder in File Explorer, through B2's S3-compatible API. Files are fetched only when a program reads them.

## What you need

- `hydrant.exe` from [Releases](https://github.com/emalinow-ctrl/hydrant/releases/latest).
- The bucket's **S3 endpoint**. It's shown on the bucket's details in the Backblaze web console, in the form `s3.<region>.backblazeb2.com`, for example `s3.us-west-004.backblazeb2.com`. The part between `s3.` and `.backblazeb2.com` is the region.
- An **application key** with access to the bucket, created under Application Keys. Backblaze shows a **keyID** and an **applicationKey** once; copy both.

## Mount it

In PowerShell, in the folder that holds `hydrant.exe`:

```powershell
$env:AWS_ACCESS_KEY_ID     = "<keyID>"
$env:AWS_SECRET_ACCESS_KEY = "<applicationKey>"

.\hydrant.exe mount-s3 https://s3.<region>.backblazeb2.com <bucket> C:\B2\<bucket> --region <region> --streaming
```

Setting the keys as environment variables keeps them out of your command history. `--access-key` and `--secret-key` work too.

- `--region` must match the region in the endpoint, for example `us-west-004`.
- `--prefix photos/` mounts only one folder of the bucket.
- `--streaming` keeps nothing on disk. Leave it out to keep what you've read on disk for next time.

Open `C:\B2\<bucket>` in File Explorer. Press Ctrl+C to stop, then run `.\hydrant.exe unmount C:\B2\<bucket>`.

## Sync changes back to B2

Mount the same way, but with `--sync --journal C:\B2\journal` in place of `--streaming`, to upload files when they're saved and closed. Hydrant never overwrites a version in the bucket it hasn't seen; see [sync.md](../sync.md). The application key needs write access for this.

## If it doesn't work

- **Access denied or signature errors:** check that `--region` matches the endpoint, and that the key is allowed to use this bucket.
- **Nothing listed:** check the bucket name and `--prefix`; names are case-sensitive.
- Run `.\hydrant.exe doctor` to check Windows itself.
