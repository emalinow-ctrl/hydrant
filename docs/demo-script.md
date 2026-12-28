# 60-second demo script

For the GIF at the top of the README. Record on Windows 11, NTFS, at 1280×720 or larger, with Explorer on the left and Windows Terminal on the right.

## Before you record (not in the clip)

```powershell
dotnet publish src/Hydrant.Cli -c Release -r win-x64 -o artifacts/win-x64
$exe = ".\artifacts\win-x64\hydrant.exe"
& $exe init-store D:\hydrant-store --small-files 10000 --large-file-mb 2048 --torture-files 16 --seed 42
```

`init-store` writes about 2 GB, so run it first. If Explorer integration is set up (see the README), open `C:\Hydrant` in Explorer once the mount is up so the cloud icons show.

## The clip

| Time | On screen | Type or do | Caption |
|---|---|---|---|
| 0–8 s | Terminal | `& $exe mount D:\hydrant-store C:\Hydrant --policy partial --hydrate-mode range --latency-ms 15 --jitter-ms 10` | 10,000 placeholders, nothing downloaded |
| 8–15 s | Explorer | Open `C:\Hydrant`, scroll the list, open `media` | Nothing downloaded yet |
| 15–22 s | Second terminal | `& $exe status C:\Hydrant\media\scrub-demo-2gb.bin` | 2 GB logical, 0 bytes on disk |
| 22–32 s | Second terminal | Read 64 KB at 1 GiB (snippet below), then `status` again | Only the bytes you read are fetched |
| 32–38 s | Mount terminal | Point at the `FETCH` and `XFER` lines | 4 KB-aligned, exact ranges |
| 38–45 s | Explorer | Right-click the file, **Free up space** | Back to a cloud icon |
| 45–58 s | Terminal | Re-mount with `--policy full --hydrate-mode range`, then `& $exe torture C:\Hydrant --store D:\hydrant-store --readers 64 --cancel-rate 0.35 --rounds 1 --seed 42 --dehydrate-between-rounds` | 64 readers, random cancels, every SHA-256 matches |
| 58–60 s | Terminal | Ctrl+C the mount, `& $exe unmount C:\Hydrant` | Clean unmount |

Read snippet for 22–32 s:

```powershell
$fs = [IO.File]::OpenRead("C:\Hydrant\media\scrub-demo-2gb.bin"); [void]$fs.Seek(1GB, 'Begin'); $fs.Read((New-Object byte[] 65536), 0, 65536); $fs.Dispose()
& $exe status C:\Hydrant\media\scrub-demo-2gb.bin
```

`--rounds 1` keeps the torture beat inside 13 seconds; use `--rounds 3` if the clip has room. To run every beat without recording, use `.\scripts\demo.ps1 -HydrantExe $exe`.

## After recording

1. Export a GIF under about 10 MB (ScreenToGif works) and save it as `docs/demo.gif`.
2. In `README.md`, replace the `<!-- demo GIF -->` comment with `![Hydrant demo](docs/demo.gif)`.
