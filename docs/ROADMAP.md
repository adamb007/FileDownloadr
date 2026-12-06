# FileDownloadr roadmap

## Current status (2026-12-06)
Phase 1 engine, CLI and automated tests are done: 145 xUnit tests pass (`dotnet test`, ~4 s) and the build has
no warnings. **Next step: try real downloads with the CLI** against a range of servers, then start Phase 2.

Test coverage (`tests/FileDownloadr.Core.Tests`):
- `FakeFileServer` (`HttpMessageHandler`): ranges, ETag/Last-Modified/If-Range, optional Content-Length,
  Content-Disposition, slow reads, injected status codes with Retry-After, stalls, dropped connections,
  replacing the file mid-download, and a count of body bytes served
- Engine: byte-identical multi-connection downloads (1-32 connections), dynamic segmentation, single-connection
  fallback, unknown length, empty file, pause/resume with a fresh engine (no bytes fetched twice), repeated
  pauses, file changed between sessions (ETag, Last-Modified, size, ranges dropped) or during a download
  (If-Range), deleted `.part` file, retries for drops/5xx/429/stalls, Retry-After, giving up after
  `MaxRetries` with `Failed` saved, permanent errors not retried, file naming and never overwriting
- Unit tests: `SegmentPlanner`, `FileNameResolver`, `FilePaths`, `JsonFileStateStore`, `HttpRequests`,
  `ResourceProbe`, progress maths, option validation
- Resume re-checks the file with retries (temporary errors, servers that never answer) and a timeout
- Connection limits: extra connections step aside on 429 or when out of retries; the last one keeps retrying

## Phase 1: Download engine
- [x] Multi-connection downloads using HTTP range requests
- [x] Dynamic segmentation (idle connections take over half of the largest remaining segment)
- [x] Pause and resume, including after closing the app (progress saved to disk)
- [x] Automatic retries with backoff for dropped connections, stalls and server errors (honours `Retry-After`)
- [x] Adapts to servers that limit connections: on 429, or when a connection runs out of retries, it steps aside and the rest carry on
- [x] Detects when the file changed on the server and restarts cleanly
- [x] Single-connection fallback for servers without range support (or unknown size)
- [x] File name from `Content-Disposition` / URL / content type, sanitised for Windows
- [x] Never overwrites: `file (1).ext` naming
- [x] Temporary `.part` files, moved into place only when complete
- [x] Command-line tool for testing
- [x] Automated tests

## Phase 2: Queue and desktop app (Avalonia)
- [ ] Avalonia UI app: download list, add-download dialog, progress, pause/resume/cancel
- [ ] Queue with a maximum number of simultaneous downloads
- [ ] Speed limiter (global and per download)
- [ ] Default download folder and per-download override
- [ ] Category rules: sort by file type into subfolders (user-editable; can be switched off)
- [ ] Name-clash preference: rename / overwrite / ask
- [ ] SQLite storage for queue and history
- [ ] Windows features behind interfaces: tray icon, notifications, start with Windows, shut down when finished

## Phase 3: Stream downloads
- [ ] Content-protection check (see CLAUDE.md, rule 1), with tests, built **before** any stream download code
- [ ] HLS: master/media playlists, variant selection (best quality by default, MP4-compatible codecs preferred), AES-128 (identity key format only)
- [ ] DASH: MPD parsing, representation selection
- [ ] Parallel chunk download reusing the engine
- [ ] Built-in pure C# remuxing, never re-encoding:
  - [ ] fMP4/CMAF segments → `.mp4` (merge separate audio/video tracks)
  - [ ] MPEG-TS segments → `.mp4`
  - [ ] WebM segments (VP8/VP9/AV1 + Opus/Vorbis) → `.webm`
  - [ ] `.mkv` fallback for codec mixes that fit neither
- [ ] Subtitles saved alongside as `.vtt` / `.srt`

## Phase 4: Licensing
- [ ] Trial period
- [ ] Offline-verified signed licence keys (Ed25519)
- [ ] Payment provider integration (Paddle / Lemon Squeezy / FastSpring)

## Phase 5: Release
- [ ] Code signing (Azure Trusted Signing)
- [ ] Windows installer (MSIX and/or Inno Setup), winget
- [ ] Auto-update

## TODO (later)
- [ ] Browser integration: Manifest V3 extension (Chrome/Edge/Brave/Opera/Vivaldi, then Firefox) handing downloads to the app via Native Messaging, passing cookies, referrer and headers. Rules for file types, minimum size, bypass key and ignored sites
- [ ] Video grabbing: detect media streams on the current page (subject to the DRM rule)
- [ ] Optional ffmpeg add-on (LGPL build, run as a separate process) for real format conversion / re-encoding when the user explicitly asks for it
- [ ] Clipboard monitoring for copied links
- [ ] FTP support (FluentFTP, MIT)
- [ ] Sparse/fast preallocation of `.part` files to avoid NTFS zero-filling on very large files
- [ ] macOS port (Apple developer account, notarisation, macOS implementations of platform interfaces)
- [ ] Linux build
