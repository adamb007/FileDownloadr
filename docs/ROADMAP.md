# FileDownloadr roadmap

## Current status (2026-12-07)
Phases 1 and 2 are complete, apart from clicking a notification after the app has closed (left for the installer). The
Avalonia app (`src/FileDownloadr.App`) has Current and Completed tabs, Add Download and Settings dialogs,
pause/resume/remove, overall and per-download speed limits (presets or any value), and the number of downloads at
once in the status bar. Unfinished and finished downloads are kept in one SQLite database (`downloads.db`), which
imports the JSON files of earlier versions the first time. The app lives in the notification area (closing the window
hides it), shows Windows notifications when downloads finish or fail, can start when the user signs in, can sleep or
shut down once everything has finished, and a second copy hands its link to the first. The download lists sort by
any column (click the header), their columns can be resized by dragging, and several downloads can be selected (Ctrl
or Shift) and paused, resumed, removed, opened or limited together. Downloads to the download folder are sorted into
subfolders by file type (Compressed, Documents, Music, Pictures, Programs, Video; editable in Settings, and can be
switched off). When a download's name is already taken, the user's preference decides: keep both (the download gets a
number), replace the file once the download finishes, or ask when adding. Phase 3 has started with the
content-protection check (`Core/Streams/ContentProtection`), which every stream download will go through: HLS
playlists, DASH manifests, and MP4/CMAF, MPEG-TS, WebM and packed-audio segments. HLS playlists can be read
(`Core/Streams/Hls`, only after passing the check), the best quality chosen (preferring MP4 codecs for the same
picture) with its audio track in the user's language and its subtitles. `HlsDownloader` downloads the chosen
quality's segments (and its separate audio) several at once into a folder, decrypting AES-128 and checking every
segment before it is saved; running it again fetches only what is missing, and live streams are recorded until they
end or recording is stopped. `StreamRemuxer` joins fragmented MP4 / CMAF, MPEG-TS and packed-audio segments into one ordinary `.mp4`
(separate audio and video merged, every frame copied as it is, checked for protection again); streams that would need
WebM or MKV are refused before downloading. Streams are in the queue and the app: a `.m3u8` link (or one the server
calls an HLS playlist) added in the app shows its qualities in the Add Download dialog, best first, and the one chosen
is downloaded with progress (an estimated size), pause/resume (also across restarts), Recording and Joining shown in
the list, Stop recording for live streams (the toolbar and the row menu), and saved as an `.mp4` in the usual folder
and history. A protected stream, or one that can't be saved yet, is refused in the dialog. The command-line tool
downloads a `.m3u8` link the same way (`--max-height` to pick a smaller quality); Apple's fMP4 test stream and Mux's
MPEG-TS test stream (Big Buck Bunny, H.264 + AAC, 184p and 720p, through the CLI and through the queue) came out
playable and seekable in Windows. 613 tests pass (`dotnet test`: 483 engine, 130 app) and the build has no warnings.
**Next step:** DASH (MPD parsing and representation selection), then WebM output.


App tests (`tests/FileDownloadr.App.Tests`, xunit v3 because Avalonia's headless runner needs it):
- View models against the fake server: adding from the clipboard (only a single http(s) link is offered), server
  errors shown in the dialog, crash-interrupted downloads, pause/resume buttons following the selection, remove
  asking first only for unfinished downloads, opening files, finished downloads moving to the Completed tab and
  staying there after a restart, clearing that list, overall and per-download speed limits (presets, custom values,
  cancelling), downloads at once, settings saved or cancelled, closing
- The download lists: sorting by each column (up, down, back to the usual order; remembered after a restart; rows
  moving when downloads start or stop but not on every progress report), dragging column boundaries (limits, saved
  widths, odd settings ignored), and several selected downloads paused, resumed, removed (asking once), opened, copied
  or speed-limited together, with a row's menu acting on the selection only when that row is part of it
- Sorting by type: a download goes in the subfolder for the name the server gives it, other types and downloads saved
  elsewhere aren't sorted, switching it off, the Add dialog's hint, editing the categories in Settings (adding,
  removing, renaming, blank rows ignored, restoring the usual ones), unusable folder names refused with a reason, and
  a hand-edited settings file losing only the categories it can't use
- Names already taken: keeping both by default, replacing without asking, asking (replace, keep both, or cancel and
  leave the Add dialog open to pick another name), and the preference saved by name in the settings file
- Working in the background: notifications for finished and failed downloads (not while the window is in front or
  when switched off; their buttons open the file, the folder or try again), sleep/shut down once after the last
  download (countdown, cancelling, waiting for downloads, only what the computer supports), the tray hint shown once,
  the tray tooltip, starting at sign-in (and explaining failures), links from a second copy
- Platform pieces: command-line arguments, the single-instance pipe (a second copy refused and its arguments passed
  on), the toast XML (escaped) and click routing, and the Windows `Run` value (in a test key of its own)
- Stream links: the qualities offered in the Add dialog (labels with picture, bit rate and codec when there's a
  choice, the same picture with other audio listed once), the link fixed while one is chosen, the one chosen saved as
  an `.mp4`, cancelling while choosing, a protected stream refused in the dialog, a live recording shown as Recording
  and saved by Stop recording from the toolbar, and what a stream's row says while downloading, joining, recording,
  paused or stopping
- The real windows rendered headless with Skia, checking what they show (both tabs, the drop-down menus and the
  right-click speed limit menu, clicking a column header to sort, dragging a column boundary with the mouse (the rows
  follow), Ctrl+click selecting a second row and the selection kept when rows are re-sorted, the When done menu,
  Settings (both tabs, a category that can't be saved, the name-taken choice) with and without the system options,
  the "file already exists" question, a stream's qualities in the Add dialog (the engine's questions, the quality and
  a name already taken, asked on the UI thread), stream rows recording, downloading and joining with Stop recording on
  the toolbar and the row menu, the shut-down countdown, the app icon, dialog buttons the same size with centred
  text) and saving light and dark screenshots to
  `bin/<Debug|Release>/net10.0-windows10.0.19041.0/screenshots`

Engine test coverage (`tests/FileDownloadr.Core.Tests`):
- `FakeFileServer` (`HttpMessageHandler`): ranges, ETag/Last-Modified/If-Range, optional Content-Length,
  Content-Disposition, slow reads, injected status codes with Retry-After, stalls, dropped connections,
  replacing the file mid-download, and a count of body bytes served
- Engine: byte-identical multi-connection downloads (1-32 connections), dynamic segmentation, single-connection
  fallback, unknown length, empty file, pause/resume with a fresh engine (no bytes fetched twice), repeated
  pauses, file changed between sessions (ETag, Last-Modified, size, ranges dropped) or during a download
  (If-Range), deleted `.part` file, retries for drops/5xx/429/stalls, Retry-After, giving up after
  `MaxRetries` with `Failed` saved, permanent errors not retried, file naming and never overwriting unless asked to
  (replacing only once finished, remembered across a pause, falling back to a new name if the file can't be replaced)
- Sorting by type: the server's file name decides the subfolder, and a rule can never save outside the folder
- Content protection (CLAUDE.md, rule 1), with sample playlists and manifests in `Streams/Samples` and built segments:
  HLS keys (FairPlay, Widevine, PlayReady key formats, SAMPLE-AES and its variants, session keys, a key that only
  starts part-way through, FairPlay key URIs, Adobe Access) refused and AES-128 with an identity key allowed; DASH
  `ContentProtection` (any scheme, any case or namespace), `pssh` and `default_KID`; MP4 `pssh`, `tenc`, `sinf`,
  `encv`, `enca`, `enct`, `encs`, `senc` and their PIFF forms, wherever they are nested (but not in the media itself);
  MPEG-TS scrambling, conditional access and SAMPLE-AES stream types; encrypted WebM tracks. Anything unreadable,
  cut short, malformed, loaded from elsewhere or in an unknown format is refused as uncertain
- HLS playlists: qualities and tracks, segments (sequence numbers, durations, byte ranges carried on from the last
  segment, init sections, discontinuities, gaps), AES-128 keys (until the next key, IV from the sequence number,
  inline keys), live playlists, protected playlists refused before anything is read, and every reason a playlist
  can't be read; choosing the best quality (picture, frame rate, MP4 codecs, bandwidth), the audio track (user's
  language, default, audio inside the video), subtitles, the container from the codecs, and AES-128 decryption
- HLS downloads (`FakeStreamServer`): the best quality and its separate audio, links resolved after redirects, AES-128
  (keys fetched once, inline keys, IVs, encrypted init segments, a wrong key refused), fragmented MP4 cut up by byte
  range (also when the server ignores ranges), protected init segments, segments and qualities refused with nothing
  saved, retries, a missing segment failing the download, running again fetching only what is missing, gaps, live
  streams (recorded until they end, segments missed, stopping a recording, a playlist that stops changing), pausing,
  recording again keeping what the playlist no longer lists (the saved list of segments, used up to any damage), a
  quality asked for only when there is a choice of ones that can be saved
- Streams in the queue (`StreamQueueTests`, a real stream built in the tests): a `.m3u8` link saved as one `.mp4` in the
  best quality (temporary pieces gone, history kept), the quality chosen saved and WebM-only ones not offered, not
  choosing adding nothing, a link the server calls a playlist saved as a stream and a plain `.m3u` list saved as a file,
  protected and WebM-only streams refused when added, pause and resume fetching nothing twice, a live recording saved
  when stopped, a paused recording keeping what it recorded after the playlist moved on, carrying on after a restart,
  removing deleting the pieces, a failure kept for retrying, Stop recording ignored for finished streams; stream names
  from links (`HlsLinkTests`)
- Remuxing fragmented MP4 (built CMAF segments, read back by an independent reader in the tests): separate audio and
  video merged with every sample's bytes, duration, composition offset and sync flag kept, the header first and the
  tracks interleaved by time; one init with both tracks, fragments whose data follows the one before, values left to
  the fragment header or the init segment; a new init after a discontinuity (a second codec description, another
  timescale); edit lists kept and a later-starting track delayed; negative composition offsets; 64-bit offsets;
  subtitle tracks left out; protected init and media segments refused again; WebM codecs and damaged segments
  refused with a reason
- Remuxing MPEG-TS (segments built packet by packet in the tests, H.264 parameter sets written bit by bit): H.264 and
  AAC with every picture and frame copied exactly (start codes to lengths, parameter sets moved to the sample entry,
  ADTS headers left out), composition offsets and the first picture shown starting the track, audio frames spanning
  PES packets, the 33-bit clock wrapping, a discontinuity carrying on with the new picture size as a second sample
  entry, pictures split over PES packets, pictures before the first parameter sets left out, recovery points and
  non-square pixels, packed audio kept in sync by its ID3 timestamp, small timestamp jitter ignored but gaps kept;
  MP3, AC-3 and E-AC-3 (by stream type or descriptor, frames of fewer than six blocks joined); HEVC, MPEG-2 and
  unknown audio/video refused rather than left out; metadata streams left out; SAMPLE-AES streams refused again
- Unit tests: `SegmentPlanner`, `FileNameResolver`, `FilePaths`, `HttpRequests`, `ResourceProbe`, progress maths, option
  validation
- Database (`DownloadDatabase`): every field round-trips, oldest first (saving again keeps the order), unreadable rows
  skipped, history add/replace/remove, the file not held open, many saves at once from several objects, a damaged
  file kept aside, a newer schema left alone, version 1 and 2 databases upgraded, a stream download's state round-tripping, write failures reported as `IOException`, importing the old JSON files
  once (unreadable ones left in place)
- Resume re-checks the file with retries (temporary errors, servers that never answer) and a timeout
- Connection limits: extra connections step aside on 429 or when out of retries; the last one keeps retrying
- Cancel (`RemoveAsync`): deletes the `.part` file and saved progress, refuses while the file is in use, and never
  deletes anything outside the engine's temp folder
- Speed limiter: timing maths with a manual clock (bursts, fair turns, average speed, limit changes), and real
  downloads under engine-wide and per-download limits; waiting for the limit is never mistaken for a stall
- Queue (`DownloadManager`): at most N downloads at once in the order added, pause/resume (including resuming
  while still stopping), remove (partial file deleted, finished file kept), failed downloads freeing their slot
  and retrying, raising the limit, closing and carrying on next time, crash recovery (interrupted downloads
  paused, not resumed), per-download limits kept across restarts, progress events, finished downloads kept in
  the history across restarts until removed or cleared (files kept)

## Phase 1: Download engine
- [x] Multi-connection downloads using HTTP range requests
- [x] Dynamic segmentation (idle connections take over half of the largest remaining segment)
- [x] Pause and resume, including after closing the app (progress saved to disk)
- [x] Automatic retries with backoff for dropped connections, stalls and server errors (honours `Retry-After`)
- [x] Adapts to servers that limit connections: on 429, or when a connection runs out of retries, it steps aside and the rest carry on
- [x] Detects when the file changed on the server and restarts cleanly
- [x] Single-connection fallback for servers without range support (or unknown size)
- [x] File name from `Content-Disposition` / URL / content type, sanitised for Windows
- [x] Never overwrites unless the user chooses to replace: `file (1).ext` naming
- [x] Temporary `.part` files, moved into place only when complete
- [x] Cancel: deletes a download's saved progress and partial file
- [x] Command-line tool for testing (`--list`, `--cancel`, average speed when done)
- [x] Automated tests

## Phase 2: Queue and desktop app (Avalonia)
- [x] Avalonia UI app: download list, add-download dialog, progress, pause/resume/remove, settings, light/dark theme
- [x] Current and Completed tabs; finished downloads stay listed after a restart until removed or cleared
- [x] Queue with a maximum number of simultaneous downloads (`DownloadManager`; downloads carry on after closing the app)
- [x] On startup, show downloads still saved as `Downloading` (the app crashed or was killed) as interrupted, ready to resume
- [x] Speed limiter (global and per download, presets or a custom value, changeable while downloading; CLI `--limit`)
- [x] Number of downloads at once, from the status bar or Settings (1-10)
- [x] Default download folder and per-download override
- [x] Starting a second copy brings the running window to the front and passes on any link (named pipe, per user)
- [x] Download list: sortable and resizable columns, selecting several downloads at once
- [x] Category rules: sort by file type into subfolders (user-editable; can be switched off)
- [x] Name-clash preference: keep both (numbered) / replace / ask
- [x] SQLite storage for queue and history (`downloads.db`, replacing the JSON state files and `history.json`, which are imported once)
- [x] Notification-area icon (open, add, pause/resume all, when done, exit); closing the window keeps the app running
- [x] Windows features behind interfaces: notifications (finished/failed, with Open, Show in folder, Try again), start
      with Windows (in the notification area), sleep or shut down when downloads finish (with a 60-second countdown)
- [ ] Clicking a notification after the app has closed (needs a COM activator, best done with the installer)

## Phase 3: Stream downloads
- [x] Content-protection check (see CLAUDE.md, rule 1), with tests, built **before** any stream download code
- [x] HLS: master/media playlists, variant selection (best quality by default, MP4-compatible codecs preferred), AES-128 (identity key format only)
- [x] HLS download: fetch the chosen playlists (live ones until they end), segments and keys
- [x] Streams in the queue and the app (choosing the quality, progress, pause/resume, stop recording)
- [ ] DASH: MPD parsing, representation selection
- [x] Parallel chunk download reusing the engine (its connections, retry rules and speed limits)
- [ ] Built-in pure C# remuxing, never re-encoding:
  - [x] fMP4/CMAF segments → `.mp4` (merge separate audio/video tracks)
  - [x] MPEG-TS segments → `.mp4` (H.264; AAC, MP3, AC-3, E-AC-3 up to 5.1), and packed audio (HEVC in TS not yet)
  - [ ] WebM segments (VP8/VP9/AV1 + Opus/Vorbis) → `.webm`
  - [ ] `.mkv` fallback for codec mixes that fit neither
- [ ] Subtitles saved alongside as `.vtt` / `.srt`

## Phase 4: Licensing
- [ ] Trial period
- [ ] Offline-verified signed licence keys (Ed25519)
- [ ] Payment provider integration (Paddle / Lemon Squeezy / FastSpring)

## Phase 5: Release
- [ ] App icon and branding
- [ ] Code signing (Azure Trusted Signing)
- [ ] Windows installer (MSIX and/or Inno Setup), winget; uninstalling removes the `Run` value and the
      `AppUserModelId\FileDownloadr` key the app creates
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
