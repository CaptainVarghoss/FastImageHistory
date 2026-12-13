# Fast Image History Extension for SwarmUI

A SwarmUI extension that adds a **Fast History** tab to replace the built-in **History** tab.
This improves performance, automatically updates the database, and keeps the database synced in real-time.


## What It Fixes & Adds

- **No 1,000-item limit**: Indexes and displays all files in your output directory with server-side pagination (`200` items per page + automatic infinite scroll and "Load All" option).
- **Sub-20ms listing & search**: Keeps a compact LiteDB metadata/EXIF database (`Data/FastImageHistory/<rootHash>/index.ldb`) mirrored in memory so browsing, sorting, and filtering happen in milliseconds rather than minutes.
- **Fast metadata & EXIF indexing**: Uses ImageMagick header ping (`MagickImage.Ping`), `ATL.Track`, and native container parsers to read PNG chunks, EXIF tags, IPTC, XMP, video/audio tags, and `.swarm.json`/`.txt` sidecars without decoding full-resolution pixel buffers.
- **Live filesystem sync**: Attaches recursive `FileSystemWatcher`s (with debouncing and automatic error reconciliation) and pushes real-time deltas to the browser over WebSocket (`FastHistoryWatchWS`).
- **Persistent disk thumbnail cache**: Stores compressed WebP thumbnails (plus animated WebP previews for GIF/animated WebP/video) under `Data/FastImageHistory/<rootHash>/thumbs/` with mtime+size cache validation, HTTP `ETag` / `Cache-Control`, on-demand priority generation, and a background **Cache All Thumbs** pre-warmer.
- **Robust EXIF & metadata keyword search**:
  - Plain keywords (`cat neon`) match across prompts, models, LoRAs, PNG chunks, EXIF tags, XMP, IPTC, and file paths.
  - Quoted phrases: `"best quality"`
  - Exclusion: `-blurry`
  - Disjunction: `cat OR fox`
  - Field operators: `prompt:`, `neg:`, `model:`, `lora:`, `sampler:`, `seed:`, `steps:>=25`, `cfg:5..8`, `width:>=1024`, `height:`, `exif:`, `file:`, `folder:`, `ext:`, `type:`, `starred:true`, `has:exif`, `no:metadata`
- **Full SwarmUI compatibility**: Supports Star/Unstar, Delete, Reuse Parameters, Full View + arrow-key navigation, Compare, Multi-select bulk actions, Drag & Drop to Init/Prompt/Editor, and an **Inspect EXIF / Metadata** modal.

## Installation / Usage

1. Place this folder at `src/Extensions/FastImageHistory/`.
2. Launch (or restart) SwarmUI—SwarmUI automatically compiles and loads the extension on startup.
3. Open the **Generate** page and select the **Fast History** tab in the bottom tab bar (you can also move or hide tabs in **User -> Layout**).
