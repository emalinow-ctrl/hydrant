# Mount a Cloudflare R2 bucket

This shows a Cloudflare R2 bucket as a normal folder in File Explorer. Files are fetched only when a program reads them.

## What you need

- `hydrant.exe` from [Releases](https://github.com/emalinow-ctrl/hydrant/releases/latest).
- Your Cloudflare **account ID**. It's shown on the R2 overview page in the Cloudflare dashboard.
- An **R2 API token** with read access to the bucket (read and write if you want to sync changes back). Create one under R2 > Manage API tokens. Cloudflare shows an **Access Key ID** and a **Secret Access Key** once; copy both.

## Mount it

In PowerShell, in the folder that holds `hydrant.exe`:

```powershell
$env:AWS_ACCESS_KEY_ID     = "<Access Key ID>"
$env:AWS_SECRET_ACCESS_KEY = "<Secret Access Key>"

.\hydrant.exe mount-s3 https://<ACCOUNT_ID>.r2.cloudflarestorage.com <bucket> C:\R2\<bucket> --region auto --streaming
```

Setting the keys as environment variables keeps them out of your command history. `--access-key` and `--secret-key` work too.

- `--region auto` is what R2 expects.
- `--prefix photos/` mounts only one folder of the bucket.
- `--streaming` keeps nothing on disk. Leave it out to keep what you've read on disk for next time.

Open `C:\R2\<bucket>` in File Explorer. Press Ctrl+C to stop, then run `.\hydrant.exe unmount C:\R2\<bucket>`.

## Sync changes back to R2

Mount the same way, but with `--sync --journal C:\R2\journal` in place of `--streaming`, to upload files when they're saved and closed. Hydrant never overwrites a version in the bucket it hasn't seen; see [sync.md](../sync.md).

## If it doesn't work

- **Access denied:** the token needs access to this bucket, and the keys must be the token's S3 keys, not the token value itself.
- **Nothing listed:** check the bucket name and `--prefix`; names are case-sensitive.
- Run `.\hydrant.exe doctor` to check Windows itself.
