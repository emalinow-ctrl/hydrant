# Sample daemon configs

`hydrant daemon` and `hydrant service` can start several mounts at once from a JSON file. Each entry is the command you'd type, split into `command` and `args`:

```json
{ "mounts": [ { "command": "mount-hf", "args": ["openai-community/gpt2", "C:\\Hydrant\\models\\gpt2"] } ] }
```

| File | What it sets up |
|---|---|
| [models.json](models.json) | A HuggingFace model and dataset, sharing one local block cache |
| [s3-bucket.json](s3-bucket.json) | One S3 prefix, with at most 20 GB kept on disk |
| [archives.json](archives.json) | A remote `.zip`, a remote `.tar` and a single web file |

Run one:

```powershell
.\hydrant.exe daemon --config examples\mounts\models.json
.\hydrant.exe mounts          # from another terminal: list what's mounted
.\hydrant.exe ctl stop        # stop the daemon and disconnect every mount
```

Change the paths and URLs to your own. Backslashes in Windows paths need doubling inside JSON.

**Keep secrets out of these files.** For S3, set `AWS_ACCESS_KEY_ID` and `AWS_SECRET_ACCESS_KEY` (and `AWS_SESSION_TOKEN` if you use one) in the environment instead of passing `--access-key`. For gated HuggingFace repos, set `HF_TOKEN`.
