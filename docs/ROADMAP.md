# FileDownloadr roadmap

## Current status (2026-12-08)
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
number), replace the file once the download finishes, or ask when adding. Phase 3 (streams) is
complete. Every stream download goes through the content-protection check (`Core/Streams/ContentProtection`):
HLS playlists and DASH manifests before anything in them is read, and every MP4/CMAF, MPEG-TS, WebM and packed-audio
piece before it is saved and again as it is joined. HLS (`Core/Streams/Hls`: `.m3u8` links, AES-128 with an identity
key) and DASH (`Core/Streams/Dash`: `.mpd` links; SegmentTemplate with numbers or timelines, SegmentList, and
SegmentBase files cut up by their `sidx` or WebM Cues; multi-period; live manifests timed by the clock or UTCTiming)
are read, the best quality chosen (MP4 codecs first for the same picture, audio in the user's language), and their
pieces fetched several at once through the engine's connections, retries and speed limits (`StreamFetcher`); running
again fetches only what is missing, and live streams are recorded until they end or recording is stopped.
`StreamRemuxer` joins the pieces into one file, copying every frame as it is: `.mp4` for MP4 codecs, `.webm` for
VP8/VP9/AV1 with Opus/Vorbis and `.mkv` for other mixes (its own Matroska writer, `Core/Streams/Matroska`, with cues
so it seeks), from fragmented MP4, MPEG-TS, packed audio or WebM. Or, if the user prefers (Settings > Streams, CLI
`--keep-format`), `StreamJoiner` saves the stream in its own format, its pieces joined exactly as sent (`.ts`,
fragmented `.mp4` with separate audio as `.m4a` beside it, `.webm`, `.aac`...). MPEG-TS carries H.264 or H.265 (HEVC).
Subtitles, if switched on (Settings > Streams, CLI `--subtitles` / `--subtitles-srt`; off by default), are saved
beside the file in every language (`show.en.vtt`, `show.fr.forced.vtt`, `show.en.sdh.vtt`): WebVTT and TTML as sent,
or converted to SubRip, timed from the start of the saved video; a track that can't be had is left out. In the app a stream link shows its
qualities in the Add Download dialog, and the one chosen is downloaded with progress (an estimated size),
pause/resume (also across restarts), Recording and Joining shown in the list, Stop recording for live streams, and
saved in the usual folder and history; a protected stream is refused in the dialog. The command-line tool downloads
`.m3u8` and `.mpd` links the same way (`--max-height`, `--record-seconds`, `--keep-format`). Checked in Windows: Apple's
fMP4 and Mux's MPEG-TS HLS test streams (also as a `.ts` in their own format), Akamai's Big Buck Bunny DASH stream (as
`.mp4`, and as `.mp4` + `.m4a` in its own format), Shaka's Angel One and a SegmentBase on-demand stream, DASH-IF's
live test streams (template and timeline) recorded and stopped, an H.264/AAC stream forced into MKV, real WebM
files re-muxed, and subtitles: Shaka's Sintel (ten WebVTT-in-MP4 languages, cues at the film's published times),
Apple's bipbop MPEG-TS example (WebVTT with a timestamp map, as `.srt`) and DASH-IF's TTML-in-MP4 tracks.

Browser integration comes before Phase 4 (agreed 2026-12-08; plan below). Steps 1 to 3 are done. The browser host
(`src/FileDownloadr.BrowserHost`, installed beside the app) is what a browser extension starts through native
messaging: it answers `hello` itself and passes downloads to the app over a per-user pipe, starting the app if it isn't
running; the messages are checked as untrusted (web links only, headers the engine sets itself or that could add a
line left out). The app registers the host for Chrome, Edge, Chromium and Firefox each time it starts, and takes the
downloads as Internet Download Manager does: by the rules in Settings > Browser (file types, smallest size, sites to
leave to the browser, Alt held to leave it to the browser; links the user sends from a page's menu are always taken,
YouTube never), in the Add Download dialog filled in with the browser's name, size and page (or straight away, if
switched off), sending the browser's cookies, referrer and headers for as long as the link stays on that site. The
Chromium extension (`browser/extension`, Manifest V3) offers the browser's downloads to the app while the browser waits
for their name (cancelled and taken off the browser's list if the app takes them, otherwise the browser carries on, also
when the app can't be reached or doesn't answer in a minute), adds "Download with FileDownloadr" to links' menu, and
reports the keys held as a link is pressed; it asks for nothing more than it uses (no tabs, scripting or web traffic
permissions) and isn't allowed in private windows. Checked in real Edge 158, Brave and Opera (`browser/tools/check-browser.mjs`,
headless with a throwaway profile, the host found through Chrome's key in all three): it loads, the browser starts the
host, a clicked download reaches the app with the site's HttpOnly cookie, its name, size and referrer, accepted ones
aren't saved by the browser and declined ones are, and Alt held goes with the download; and by hand in Chrome with the
real app (Load unpacked), which took the download over. Vivaldi isn't installed here. Videos on pages get a Download
button hanging just above their top right corner, as Internet Download Manager's does (shown while the pointer is over
the video, switched off in the extension's popup): it sends the file the video plays, or the HLS/DASH playlist the page
fetched for it, to the app as a `media` download named after the page's title (taken whatever the rules, YouTube
never); it doesn't appear on protected videos (given decryption keys or asking for them) or when the source isn't
known, and the app's protection check decides in any case. Checked in real Edge 158 (`browser/tools/check-video.mjs`:
placement, staying while pointed at, a file and an HLS playlist sent with the page's title, none over a MediaSource
video with no playlist or a Clear Key protected one, none when switched off). 1030 tests pass (`dotnet test`: 799
engine, 182 app; `npm test` in `browser`: 49) and the build has no warnings.
**Next step:** browser integration step 4 (Firefox).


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
  on), the toast XML (escaped) and click routing, and the Windows `Run` value (in a test key of its own); the browser
  host registered for each browser and removed again (manifests and keys of the test's own), and the real host
  program, beside the app, answering `hello` as a browser would start it and ending on a broken message
- Browser downloads (`BrowserTests`): one from the browser shown in the Add dialog (name, size, site) and downloaded
  with the browser's cookies, referrer and headers, cancelling it, starting straight away without the dialog (and the
  dialog shown when that fails, saying why), a link changed to another site sent without them, each rule (types,
  case, size, the bypass key and other keys, ignored sites by link or page, YouTube, links the user sent, switched
  off), messages it can't use answered as failed, the Browser settings saved and used, refused with a reason, and
  hand-edited values checked; a video from the button named after its page's title and taken whatever the rules; the
  Browser tab and the dialog from the browser in screenshots
- Stream links: the qualities offered in the Add dialog (labels with picture, bit rate and codec when there's a
  choice, the same picture with other audio listed once), the link fixed while one is chosen, the one chosen saved as
  an `.mp4`, cancelling while choosing, a protected stream refused in the dialog, a live recording shown as Recording
  and saved by Stop recording from the toolbar, and what a stream's row says while downloading, joining, recording,
  paused or stopping; the same for DASH links (qualities, a protected manifest, a live recording); the Streams setting
  (one video file, or the stream's own format: saved by name, used for streams added after it, hand edits checked)
  and the Subtitles setting (off by default; as sent, saved and used for a stream added after it)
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
  MPEG-TS scrambling, conditional access and SAMPLE-AES stream types; encrypted WebM tracks; text subtitles (WebVTT,
  TTML) clear only when they really are one (not other XML, a document type, or a damaged file). Anything unreadable,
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
  best quality (temporary pieces gone, history kept), the quality chosen saved (VP9/Opus offered and saved as `.webm`,
  Dolby Vision with Opus not offered), not choosing adding nothing, a link the server calls a playlist saved as a stream
  and a plain `.m3u` list saved as a file, protected streams and ones that can't be saved refused when added, a stream
  whose playlist doesn't list its codecs renamed to the file written (never replacing a file not agreed to), pause and resume fetching nothing twice, a live recording saved
  when stopped, a paused recording keeping what it recorded after the playlist moved on, carrying on after a restart,
  removing deleting the pieces, a failure kept for retrying, Stop recording ignored for finished streams; stream names
  from links (`HlsLinkTests`); the same for DASH (`DashQueueTests`: a `.mpd` link or `application/dash+xml`, a plain XML
  file still saved as a file, a protected manifest refused before anything else is fetched, live recordings by the
  engine's clock)
- Streams saved in their own format (`StreamJoinerTests`, `StreamOutputTests`): MPEG-TS joined byte for byte into a
  `.ts`, fragmented MP4 starting with its init (written again where it changes) and separate audio as an `.m4a` beside
  it (HLS and DASH), packed audio named by its codec, every piece checked for protection again, a track mixing formats
  refused, names already taken numbered alike for both files, a format other than the one guessed renaming the file
  (a "replace" for the guessed name not carried over), the choice kept across a restart
- DASH manifests (`DashManifestTests`, `DashSelectorTests`): periods, adaptation sets and representations with
  inheritance, BaseURL at every level after redirects, every template identifier, timelines (repeats, numbers, `r=-1`
  up to now), durations, segment lists, a representation that is one file, periods timed, dynamic manifests, reasons a
  manifest can't be read, trick-mode and image sets; a protected manifest refused before anything is read (even one
  otherwise unreadable, a key ID alone); ranking (picture, frame rate, MP4 codecs, bit rate), audio by language, role
  and the video's codec family (commentary last), audio-only streams, a maximum height, finding the chosen
  representation again by id or by position and closest picture
- DASH downloads (`DashDownloaderTests`): the best quality and its audio joined with every sample, the quality chosen,
  on-demand files cut up by their `sidx` (an index of indexes followed) or a WebM file by its Cues into whole clusters,
  segment lists, links resolved after redirects and `Location`, running again fetching only what is missing, live
  recording from near the live edge (by the clock for templates), recording again keeping what the manifest dropped,
  live streams that end, have a known end or stop changing, a period change as a discontinuity, a manifest turning
  protected on reload, protected init segments and pieces refused with nothing saved
- Remuxing fragmented MP4 (built CMAF segments, read back by an independent reader in the tests): separate audio and
  video merged with every sample's bytes, duration, composition offset and sync flag kept, the header first and the
  tracks interleaved by time; one init with both tracks, fragments whose data follows the one before, values left to
  the fragment header or the init segment; a new init after a discontinuity (a second codec description, another
  timescale); edit lists kept and a later-starting track delayed; negative composition offsets; 64-bit offsets;
  subtitle tracks left out; protected init and media segments refused again; codecs that can't be carried over and
  damaged segments refused with a reason
- Remuxing to WebM/MKV (WebM segments built element by element; output read back by an independent Matroska reader
  that checks the Segment size, SeekHead, cues pointing at keyframes in real clusters): VP9 + Opus WebM segments and
  VP9/Opus fMP4 to `.webm` (OpusHead from dOps, CodecDelay/SeekPreRoll, VP9 features and colour), H.264 with B-frames +
  Opus and MPEG-TS + Opus to `.mkv` (blocks identical to the MP4's samples), AV1 + AAC staying MP4 and AV1 + Opus
  WebM, every block's bytes, timestamps and keyframe flags, a new init after a discontinuity carrying on the timeline, a
  changed configuration refused, a later-starting track, laced blocks and BlockGroups (BlockDuration, DiscardPadding),
  a whole file in one piece, 8-byte sizes; protected WebM inits, media and EncryptedBlocks refused again, a cluster cut
  across pieces and damaged clusters refused; codec mapping (Opus mapping families, AAC/MP3/AC-3/E-AC-3/FLAC, HEVC
  with pixel aspect and colour, unknown codecs named)
- Remuxing MPEG-TS (segments built packet by packet in the tests, H.264 and H.265 parameter sets written bit by bit): H.264 and
  AAC with every picture and frame copied exactly (start codes to lengths, parameter sets moved to the sample entry,
  ADTS headers left out), composition offsets and the first picture shown starting the track, audio frames spanning
  PES packets, the 33-bit clock wrapping, a discontinuity carrying on with the new picture size as a second sample
  entry, pictures split over PES packets, pictures before the first parameter sets left out, recovery points and
  non-square pixels, packed audio kept in sync by its ID3 timestamp, small timestamp jitter ignored but gaps kept;
  MP3, AC-3 and E-AC-3 (by stream type or descriptor, frames of fewer than six blocks joined); H.265 (HEVC: the SPS read
  with cropping and sub-layers, the exact `hvcC`, IRAP pictures as sync samples, to MP4 and to MKV with Opus, a
  change of parameter sets as a second entry); MPEG-2, AVS and
  unknown audio/video refused rather than left out; metadata streams left out; SAMPLE-AES streams refused again
- Subtitles (`SubtitleFormatTests`, `SubtitleWriterTests`, `SubtitleQueueTests`): WebVTT read and written (ids,
  settings, STYLE blocks, timestamp maps), SubRip (tags it knows kept, others dropped, escapes decoded), TTML (clock,
  offset, frame and tick times, nested timing, timed spans, styles by reference, `xml:space`); pieces timed from the
  video's start (HLS timestamp maps, the 33-bit wrap, DASH whole files by period, template pieces, `wvtt` and `stpp`
  samples in fragmented MP4 by their piece's start), cues sent again in the next piece joined, cues before the video
  left out, one TTML document kept byte for byte; names by language, forced and SDH; in the queue: HLS and DASH
  subtitles beside `.mp4` and `.ts`, a missing track left out, none fetched by default, protected subtitles refusing
  the download, image subtitles not offered
- Browser (`BrowserMessageTests`, `BrowserLinkTests`): native messaging frames (byte order, cut-off and over-long
  messages); a download's details read and checked (only web links; Host, Range, Accept-Encoding and the like left
  out, as are headers and cookies that could add a line or aren't ASCII; the cookies and referrer read by the
  extension replacing the request's own; long or odd details cut or dropped), the manifests and the development
  key's extension ID; the host over real pipes: `hello` answered without the app, downloads passed on as sent and
  replies back, the app started once when it isn't running, a failed reply when it can't be started, doesn't start in
  time, throws or doesn't answer, a restarted app getting the next download, two browsers served at once, a broken
  host dropped without stopping the others
- Browser rules (`BrowserRulesTests`): the file type from the browser's name or the link, the smallest size (unknown
  sizes taken), the bypass key, ignored sites with their subdomains (by link, page or referrer; not look-alikes; names
  in other alphabets), sites read from what was typed, YouTube never taken however it's sent, links and videos the user
  sent taken whatever the rules, held keys read
- Extension (`browser/tests`, `npm test` in `browser`, Node's own test runner with stand-ins for the browser): downloads
  offered with cookies, referrer, name, size, user agent and languages, taken off the browser's list when accepted, left
  to the browser when declined, failed, not installed or not answered in time; not offered at all: its own, private,
  finished, blob: and data: downloads and YouTube; the keys held (for a short while, cleared by a plain press, kept for a
  restarted service worker, only from its own content script); the link menu (added once, the link with its page and
  cookies, a reason shown when declined, the browser downloading it when the app can't be reached, YouTube refused);
  and `TheExtension_AgreesWithTheApp_OnTheHostTheKeyAndYouTube` (C#) keeping its host name, YouTube list, development
  key and permissions in step with the app
- Unit tests: `SegmentPlanner`, `FileNameResolver`, `FilePaths`, `HttpRequests`, `ResourceProbe`, progress maths, option
  validation
- Database (`DownloadDatabase`): every field round-trips, oldest first (saving again keeps the order), unreadable rows
  skipped, history add/replace/remove, the file not held open, many saves at once from several objects, a damaged
  file kept aside, a newer schema left alone, version 1 and 2 databases upgraded, HLS and DASH stream states round-tripping, write failures reported as `IOException`, importing the old JSON files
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
- [x] DASH: MPD parsing, representation selection, download (templates, timelines, lists, sidx/Cues), live recording
- [x] Parallel chunk download reusing the engine (its connections, retry rules and speed limits)
- [x] Built-in pure C# remuxing, never re-encoding:
  - [x] fMP4/CMAF segments → `.mp4` (merge separate audio/video tracks)
  - [x] MPEG-TS segments → `.mp4` (H.264, H.265/HEVC; AAC, MP3, AC-3, E-AC-3 up to 5.1), and packed audio
  - [x] WebM segments (VP8/VP9/AV1 + Opus/Vorbis) → `.webm` (also VP9/Opus/AV1 from fMP4)
  - [x] `.mkv` fallback for codec mixes that fit neither
- [x] Saving a stream in its own format instead (setting; pieces joined as sent, separate audio beside the video)
- [x] Subtitles saved alongside (setting, off by default): every language, WebVTT / TTML as sent or as `.srt`

## Browser integration (before Phase 4)
Decided 2026-12-08: the extension goes in the Chrome Web Store, Edge Add-ons and Firefox Add-ons, as Internet
Download Manager's does. To stay well inside their rules, the first release only takes over the browser's own file
downloads (nothing on pages), and YouTube and its video servers are on a fixed ignore list users can't change (a store
rule, and YouTube's scrambled video links are too close to rule 1). The button over videos on pages was asked for
early and is built (3a below); whether it goes in the first store release or comes as an update is still to be
decided (advised: an update, once the file-download version is established; its popup switch can turn it off). Any
video it offers still goes through the app's protection check.
- [x] 1. Native messaging: message format (`Core/Browser`), the browser host program (answers `hello`, passes
  downloads to the app over a per-user pipe, starting the app), registration for Chrome, Edge, Chromium and Firefox
  each time the app starts (`Platform/BrowserHosts`; Edge, Brave and Opera found it through Chrome's key when checked)
- [x] 2. The app taking downloads from the browser, as Internet Download Manager does (the Add Download dialog first,
  or straight away; cookies, referrer and headers kept only with the unfinished download, and only for the same site),
  and a Browser tab in Settings: file types, smallest size, ignored sites, bypass key (Alt)
- [x] 3. Chromium extension (Manifest V3, `browser/extension`): offering downloads to the app, "Download with FileDownloadr"
  on links, the bypass key, falling back to the browser when the app declines or can't be reached; checked in Edge,
  Brave and Opera (development ID from `browser/dev-key.txt`)
- [x] 3a. The video Download button, as Internet Download Manager's (hanging just above a video's top right corner,
  inside it when there's no room): the file the video plays or the playlist the page fetched for it, sent as a `media`
  download named after the page's title; not on protected videos, unknown sources, small ones or YouTube; a switch in
  the popup; checked in Edge (`browser/tools/check-video.mjs`)
- [x] Checked by hand: Chrome (Load unpacked) with the real app taking a download over
- [ ] Checked by hand: Vivaldi; the video button on real sites in Chrome
- [ ] Store IDs added to `NativeHostManifest` once known; the store package leaves out `key` from the manifest
- [ ] 4. Firefox (no way to take a download over before it starts: cancel and erase it instead)
- [ ] 5. Without the extension: clipboard monitoring (off by default), dropping links on the window or tray icon, and
  a `filedownloadr://` link handler
- [ ] Store packages and listing text (submitted by the owner's developer accounts)

## Phase 4: Licensing
- [ ] Trial period
- [ ] Offline-verified signed licence keys (Ed25519)
- [ ] Payment provider integration (Paddle / Lemon Squeezy / FastSpring)

## Phase 5: Release
- [ ] App icon and branding
- [ ] Code signing (Azure Trusted Signing)
- [ ] Windows installer (MSIX and/or Inno Setup), winget; uninstalling removes the `Run` value and the
      `AppUserModelId\FileDownloadr` key the app creates, and the browser host's `NativeMessagingHosts\filedownloadr`
      keys and manifests (`BrowserHosts.ForThisComputer().Unregister()`)
- [ ] Auto-update

## TODO (later)
- [ ] Video button: a choice when a page has loaded several playlists for one video (only the first one fetched
  around the time it started loading is sent now); a player in a frame whose playlist the top page fetched isn't
  matched (each frame only sees what it fetched itself)
- [ ] Optional ffmpeg add-on (LGPL build, run as a separate process) for real format conversion / re-encoding when the user explicitly asks for it
- [ ] FTP support (FluentFTP, MIT)
- [ ] Sparse/fast preallocation of `.part` files to avoid NTFS zero-filling on very large files
- [ ] macOS port (Apple developer account, notarisation, macOS implementations of platform interfaces)
- [ ] Linux build
