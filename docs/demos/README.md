# Hydrant Demos

Live Windows 11 recordings showing Hydrant mounting remote cloud storage into File Explorer with zero upfront downloads.

## 1. Cloud 1080p Video Streaming with Instant Seeking

Mounts remote cloud files onto `H:\HydrantCloud` with 0 payload bytes downloaded, opens a 1080p MP4 straight out of File Explorer in VLC, and skips ahead twice (halfway and near the end) with instant byte-range playback.

![Hydrant cloud video streaming demo](./hydrant-cloud-video-streaming.gif)

Full resolution MP4: [hydrant-cloud-video-streaming.mp4](./hydrant-cloud-video-streaming.mp4)

## 2. 5.6 GB HuggingFace Repo Instant Mount

Mounts `openai-community/gpt2` (26 files, 5.63 GB logical size) with 0 bytes downloaded, verifies `0 bytes` on disk via `hydrant status`, and streams `config.json` directly on demand.

![Hydrant HuggingFace instant mount demo](./hydrant-huggingface-instant-mount.gif)

Full resolution MP4: [hydrant-huggingface-instant-mount.mp4](./hydrant-huggingface-instant-mount.mp4)
