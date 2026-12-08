# FileDownloadr

A commercial, single-user download manager (similar in scope to Internet Download Manager), written in C# on .NET 10.
Windows is the first release target; the code must stay portable so a macOS (and possibly Linux) port is cheap later.

Phases and the TODO list live in [docs/ROADMAP.md](docs/ROADMAP.md). Keep it updated when work is completed.

## Non-negotiable rule 1: never bypass DRM

FileDownloadr must never circumvent technical protection measures. This is a legal requirement (UK CDPA s.296ZA, US DMCA §1201, EU InfoSoc Art. 6) and a product decision. It overrides any feature request.

- **Detect and refuse, failing closed.** Before any stream download starts, it must pass a single content-protection check. If protection is detected *or the result is uncertain*, the download is refused with a clear message ("This stream is DRM-protected and can't be downloaded"). There is no override, setting, flag or hidden option.
- **Allowed:** unencrypted HLS/DASH, and HLS `METHOD=AES-128` where `KEYFORMAT` is absent or `identity` (standard transport encryption with a key served openly by the same site).
- **Blocked:** HLS `SAMPLE-AES`, `SAMPLE-AES-CTR`, any non-`identity` `KEYFORMAT` (FairPlay `com.apple.streamingkeydelivery`, Widevine, PlayReady), `#EXT-X-SESSION-KEY` with those; any DASH `<ContentProtection>` element; any MP4 init segment containing `pssh`, `tenc`, `sinf`, `encv` or `enca` boxes (checked again in the muxer as defence in depth).
- **Never build:** CDM integration (Widevine/PlayReady/FairPlay), licence-server requests, key extraction, manual key entry fields, or importing keys from files or other tools.
- Every detection rule must have a test using a sample protected manifest or init segment, so the check cannot silently regress.
- The check is `Core/Streams/ContentProtection`: `CheckHlsPlaylist` (every playlist, master and media),
  `CheckDashManifest`, and `CheckSegment` (every init segment, and media segments too; AES-128 segments after
  decrypting). Stream code calls `ContentProtection.EnsureAllowed` on each result, which throws
  `ContentProtectedException` (never retried) for anything but `Clear`. Unknown formats are `Uncertain`, so a new
  format needs its own rules and samples (`tests/.../Streams`) before it can be downloaded. Parsers call the check
  themselves before reading anything (as `HlsPlaylist.Parse` and `DashManifest.Parse` do), so a parsed playlist or
  manifest has always passed it. The own-format joiner (`StreamJoiner`) and `SubtitleWriter` check every piece again
  too. Text subtitles (WebVTT, TTML) are clear only when they really are one (`Protection/SubtitleText`); a protected
  subtitle track refuses the whole download, like any other.
- If a requested feature would weaken this, refuse and explain why.

## Non-negotiable rule 2: least reprocessing

Downloaded streams are **remuxed, never re-encoded**. Output keeps the source's exact resolution, bitrate and quality. The container follows the codecs:

| Codecs | Container |
|---|---|
| H.264 / H.265 / AV1 video + AAC / MP3 / AC-3 / E-AC-3 audio | `.mp4` (default) |
| VP8 / VP9 / AV1 video + Opus / Vorbis audio | `.webm` |
| Anything that fits neither | `.mkv` |

When the same quality is offered in several codec families, prefer the MP4-compatible one. Plain file downloads are saved untouched. MP4 and WebM muxing are built into the app in pure C#; ffmpeg is only an optional, later add-on.

## Dependency licensing

The product is closed-source and sold commercially.
- Allowed: MIT, BSD, Apache-2.0, MS-PL, Unlicense and similar permissive licences.
- LGPL: only as a separate process or separately replaceable binary (e.g. the optional ffmpeg add-on), never statically linked or merged into our assemblies.
- **Never** add GPL/AGPL dependencies. Check the licence before adding any NuGet package.

## Architecture

```
src/FileDownloadr.Core    Engine. No UI and no OS-specific code.
  Downloads/              DownloadEngine, DownloadRun (one execution of a file), StreamRun (one of a stream), segment
                          planning, SpeedLimiter, state/progress models (StreamDownload: a stream's saved state)
  Queue/                  DownloadManager: the queue (max simultaneous downloads, pause/resume/remove, events for the UI)
  Http/                   HttpClient setup, resource probing, request helpers
  Files/                  File-name resolution/sanitising, collision-free paths, FileCategories (sorting by type)
  Streams/                ContentProtection: the single DRM check (rule 1) for playlists, manifests and segments;
                          Protection/ holds the rules per format. StreamCodecs picks the container (rule 2).
                          Hls/: HlsLinks (is a link a stream), playlist parsing (HlsPlaylist.Parse runs the check first), HlsVariantSelector,
                          HlsDecryption (AES-128), HlsDownloader (PlanAsync picks the quality; DownloadAsync saves
                          checked segments into a folder per track, ready for remuxing)
                          Dash/: DashLinks, DashManifest.Parse (runs the check first; DashManifestParser, DashModels),
                          DashSegments (templates, timelines, lists; sidx via Mp4/SegmentIndex, WebM Cues via
                          WebMIndex), DashSelector, DashDownloader (PlanAsync / DownloadAsync like HlsDownloader)
                          Shared by both: StreamFetcher (fetch, check, save a piece), SavedSegmentList (segments.txt),
                          SavedStream (what was saved, handed to the joiners), StreamQuality (a choice to offer)
                          StreamRemuxer: segments to one file; Mp4/ reads fragmented MP4 and writes ordinary MP4;
                          Ts/ reads MPEG-TS and packed audio (TsDemuxer, H264, H265, AudioFrames, TsReader); Matroska/
                          reads WebM and writes WebM/MKV (Ebml, WebMReader, MatroskaWriter, MatroskaCodecs)
                          StreamJoiner: the stream's own format instead (pieces joined as sent, audio as a second file)
                          Subtitles/: WebVtt, Ttml, Srt (read and write cues), SubtitleWriter (a track's pieces into
                          one file beside the video, timed from its start)
  Browser/                Browser integration: NativeMessaging (length-prefixed JSON frames), BrowserMessages (hello,
                          download and result; BrowserDownload checks what the browser sent), BrowserRules (which
                          downloads the app takes over), BrowserLink (the per-user
                          pipe from the host to the app), BrowserHostRelay (the host's work), NativeHostManifest
                          (host name, allowed extension IDs), LocalPipes (per-user pipe names, also for SingleInstance)
  Storage/                DownloadDatabase (SQLite, Microsoft.Data.Sqlite): States (IDownloadStateStore) for unfinished
                          downloads, History (IDownloadHistory) for finished ones; AppFolders
src/FileDownloadr.App     Avalonia desktop app (MVVM with CommunityToolkit.Mvvm)
  ViewModels/             Main window, rows, Add Download and Settings; no Avalonia types, so testable without a UI
  Views/                  Windows (XAML) and WindowDialogs, the Avalonia implementation of Services/IDialogs
  Services/               Settings (settings.json), formatting, IDialogs, AppArguments, SingleInstance
  Platform/               INotifications, IStartWithSystem, IPowerActions (PlatformServices), IBrowserHosts (BrowserHosts);
                          Windows/ holds the Windows implementations (toasts, Run key, sleep/shut down, native
                          messaging registration), compiled only for Windows
src/FileDownloadr.BrowserHost  The program browsers start for the extension (native messaging); copied beside the app
src/FileDownloadr.Cli     Command-line harness for exercising the engine
browser/                  The browser extension: extension/ (Manifest V3; common.js has what needs no browser,
                          extension.js the browser wiring, background.js only starts it; content.js reports keys held
                          and shows the video button, media.js what it decides without the page),
                          tests/ (Node, npm test), tools/check-browser.mjs (a real headless browser against a stand-in
                          app), tools/check-video.mjs (the video button in a real headless browser, no app needed),
                          dev-key.txt (the public key that fixes the development build's ID)
tests/FileDownloadr.Core.Tests   xUnit v2 tests; FakeFileServer simulates HTTP servers (ranges, faults, slowness)
tests/FileDownloadr.App.Tests    xUnit v3 + Avalonia.Headless: view models over the fake server, and windows rendered
                                 to screenshots (bin/<Config>/net10.0-windows10.0.19041.0/screenshots on Windows) to check the layout
```

Key engine behaviour:
- Probes with `GET` + `Range: bytes=0-0` (HEAD is unreliable). `206` with a total length means multi-connection; anything else falls back to a single non-resumable stream.
- Segments are written in place into one preallocated `.part` file with `RandomAccess.WriteAsync`. When a worker runs out of work it splits the largest remaining segment in half (dynamic segmentation). Invariant: `BufferSize * 2 <= MinSegmentSize` so a split never lands inside an in-flight read.
- Progress is persisted every `StateSaveInterval`: snapshot state first, then flush the file to disk, then save the snapshot, so saved progress never claims unwritten bytes.
- Resume re-probes the server; a changed length/ETag/Last-Modified (or `200` to a ranged `If-Range` request) restarts the download once from scratch.
- `DownloadManager`: `LoadAsync`, subscribe to events, then `Start()`. Closing it saves running downloads as
  `Queued` so they carry on next time; a download still saved as `Downloading` means the app crashed, so it loads
  as `Paused` with `WasInterrupted`. Events come on background threads: the UI must post them to its dispatcher,
  never block on it.
- Finished downloads: the engine deletes their saved state; `DownloadManager` (given an `IDownloadHistory`) keeps
  them in the history so they stay listed after a restart. Removing or clearing them never deletes the files.
  The CLI uses no history.
- Storage: one SQLite file (`AppFolders.OpenDatabase()`). Each operation opens and closes its own connection (no
  pooling, nothing to dispose), and operations on one file are taken one at a time in-process. SQLite errors surface
  as `IOException`, which the engine and queue already tolerate. A schema change updates `Schema` (used for new
  databases), adds a step to `DownloadDatabase.Upgrades` for existing ones, and bumps `SchemaVersion`
  (`PRAGMA user_version`); a database from a newer version is refused, a damaged one kept aside as `.damaged`. The
  JSON files of earlier versions are imported once, when the database is created.
- Sorting by type: `DownloadRequest.ChooseSubfolder` is asked for a subfolder once the server has given the file
  name; the engine accepts only a single safe folder name, so a download never lands outside the folder asked for. The
  app passes one (from `AppSettings.Categories`) only when saving to the usual download folder with sorting switched on.
- Names already taken: the engine never overwrites unless `DownloadRequest.WhenFileExists` (asked when the download
  is added, if the name is taken) answers `Replace`. That is saved as `DownloadState.ReplaceExisting` and applied only
  once the download has finished; if the file can't be replaced, the download gets a numbered name instead.
- Streams (`HlsDownloader`, `DashDownloader`, both through `StreamFetcher`): segments are fetched whole into memory (up to `MaxSegmentBytes`), decrypted, checked, then
  written to `<sequence>.seg` via a `.tmp` file, so a saved segment has always passed the check and a rerun skips it.
  It uses the engine's `HttpClient`, options and overall `SpeedLimiter`, and the same `RetryPolicy` as file downloads.
- Remuxing (`StreamRemuxer`): reads every init and media segment again (checking each for protection), collects each
  track's samples (where they are, durations, composition offsets, sync flags) and `Mp4Writer` writes an ordinary MP4
  with the header first and chunks interleaved by time, copying the sample bytes unchanged. Tracks are matched across
  init segments by kind and position; a changed codec description becomes another sample entry. MPEG-TS and packed
  audio (`TsReader`) are rewritten into a temporary `.samples` file beside the output (H.264 and H.265 start codes become
  lengths, parameter sets go into the sample entry (`avcC` / `hvcC`), ADTS headers are dropped; nothing else changes) and timed on one 90 kHz
  timeline per track (33-bit wrap, a discontinuity carries on from the previous segment's end, audio follows its
  timestamps only across a real gap). Other formats should turn their input into `Mp4OutputTrack`s (samples pointing
  into files) and reuse the writer. `StreamCodecs` picks `.mp4`, `.webm` or `.mkv` from the codecs; for the last two
  the same tracks go to `MatroskaWriter` instead (WebM input is read by `WebMReader`/`WebMInput`; blocks keep their
  bytes, timestamps and keyframe flags; cues so the file seeks). `StreamRemuxer.EnsureCanSave(plan)` refuses before
  downloading what can't be saved (only Dolby Vision outside MP4 for now). Tests read the output back with
  `Mp4Inspector`, which works every sample out from the tables independently of the app's reader, and with an
  independent Matroska reader for WebM/MKV.
- Own format (`StreamOutput.Original`, from `AppSettings.StreamOutput` / CLI `--keep-format`; default `Remux`):
  `StreamJoiner` checks every piece again and joins each track's pieces byte for byte (an init written again where it
  changes): `.ts`, fragmented `.mp4` (`.m4a` if audio only), `.webm`, or packed audio by codec. A separate audio track
  becomes a second file beside the main one (`FinishedFiles.MoveBeside`). The extension is guessed when the download is
  added (`OriginalExtensionAsync` / `DashStreamPlan.OriginalExtension`); if the file written differs, `StreamRun`
  renames the download and drops a "replace" that was agreed for the guessed name.
- Subtitles (`SubtitleOutput`, from `AppSettings.Subtitles` / CLI `--subtitles`, `--subtitles-srt`; default `None`,
  when none are fetched): the plan lists every subtitle track (HLS `SUBTITLES` renditions, DASH text adaptation sets,
  WebVTT preferred, image TTML and in-video captions not offered), kept in `StreamDownload.Subtitles` only when wanted.
  The downloaders fetch them as extra tracks (`subtitles-N` folders, live too); one that fails for any reason but
  protection or stopping is left out (`StreamFetcher.IsSkippable`), so the video is still saved. `SubtitleWriter.WriteAllAsync`
  then writes each beside the video as `name.<lang>[.forced][.sdh].vtt|.ttml|.srt`: WebVTT text or `wvtt` samples as
  `.vtt`, TTML text or `stpp` samples as `.ttml` (one document needing no change is kept byte for byte), or `.srt`.
  Cues are timed from the video's start: HLS on the media timeline (`X-TIMESTAMP-MAP`, nearest 33-bit wrap; without
  one, cue times are taken as from the start) against `StreamRemuxer.StartAsync` (the first pieces' start, as the
  remuxer takes it); DASH on the manifest's timeline (a whole file from its period, MP4 samples from their piece's
  start) against the main track's first piece. Cues repeated across pieces are joined; cues before the video are left out.
- Streams in the queue: `DownloadEngine.CreateAsync` treats a `.m3u8` link, or one the server calls an HLS playlist
  (`HlsLinks`; not `audio/x-mpegurl`, also used for plain M3U lists), or a `.mpd` link or `application/dash+xml`
  (`DashLinks`; `StreamDownload.Format`, and the chosen representations by `DashRepresentationKey`), as a stream: it plans it (asking
  `DownloadRequest.ChooseStreamQuality` when several qualities can be saved), refuses protected or unsaveable streams
  there, and saves `DownloadState.Stream` (the chosen playlists, live/stopped flags, progress; the `stream` column).
  `RunAsync` then runs a `StreamRun`: segments into `temp/streams/<id>` (each track's `segments.txt` lists what is saved
  for joining, so a resumed recording keeps what the live playlist no longer lists), then `StreamRemuxer` into the
  `.part` file, then the same move into place as files (`FinishedFiles`). Its progress carries `StreamStage`
  (Downloading, Recording, Joining) and an estimated total from the pieces so far (none while recording); stage changes
  are reported at once. `DownloadManager.StopRecordingAsync` stops a live recording (saved, so a paused one is put back
  in the queue to be joined rather than recorded further). Removing a stream deletes its work folder too. Live DASH
  works out which pieces exist from the engine's `StreamClock` (a `TimeProvider`, set by tests).
- Browser integration (plan and decisions in the roadmap): the extension talks to `FileDownloadr.BrowserHost` (native
  messaging, host name `filedownloadr`), which answers `hello` itself and passes every other message as sent to the app
  over a per-user pipe (`BrowserLinkServer.AppPipe`), starting the app (`--tray`, through the shell so it doesn't
  inherit the browser's pipes) if it isn't running; whenever the app can't be reached or doesn't answer, the reply is a
  failed `result` so the browser downloads the file itself. Nothing but messages may be written to the host's standard
  output. Anything from the pipe is untrusted (any program of the user can open it): `BrowserDownload.Parse` keeps only
  web links and headers safe to send again. The app replies once it has a download, not once the user has decided
  (`MainWindowViewModel.TakeFromBrowser`, on the UI thread): `BrowserRules.Check` (from Settings > Browser) declines what
  the browser should keep (wrong type, too small, an ignored site by link, page or referrer, the bypass key held; links
  and videos the user sent are always taken; YouTube never), otherwise it's added as Internet Download Manager does: in
  the Add Download dialog (`AddDownloadViewModel.FromBrowser`), or straight away if `ConfirmBrowserDownloads` is off
  (the dialog then shows only when that fails). The browser's headers go with the download only while its link stays
  on the same host and port, and are kept in its saved state only until it finishes (the history has none). The
  app registers the host each time it starts (`BrowserHosts.RegisterInstalledHost`): manifests in the data folder's
  `Browser` folder, and `HKCU\Software\{Google\Chrome, Microsoft\Edge, Chromium, Mozilla}\NativeMessagingHosts\filedownloadr`;
  tests use keys and folders of their own. Allowed extension IDs are in `NativeHostManifest`. YouTube is never handled
  (`BrowserRules.NeverHandled`, and the same list in the extension's `common.js` and `media.js`).
- The extension offers each browser download in `downloads.onDeterminingFilename` (the browser waits for the name):
  accepted means cancel and erase it, anything else (or no answer within a minute) means `suggest()` so the browser
  carries on. It never offers its own downloads (its fallback for links), private-window ones (`"incognito":
  "not_allowed"`), non-web links or YouTube. Its permissions are only what it uses (a C# test pins the list, the host
  name, the YouTube list and the development key): no `tabs`, `scripting` or `webRequest`, so the stores' review stays
  simple; headers it sends are the browser's user agent and languages, plus cookies from `chrome.cookies`. Keep the
  extension plain JavaScript with no build step or dependencies. The store package leaves out the manifest's `key`.
- The video button (`content.js`, decisions in `media.js`, a classic script since content scripts aren't modules): a
  closed shadow-DOM element, fixed just above the top right corner of the largest suitable video under the pointer
  (inside it when there's no room), hidden 2 s after the pointer leaves both, moved into whatever is full screen. The
  link is the video's own http(s) `currentSrc`, otherwise the first `.m3u8`/`.mpd` the page fetched (resource timing)
  from 10 s before the video started loading; no button for videos with `mediaKeys` or an `encrypted` event (rule 1:
  the app checks again anyway), unknown sources, small ones, or on YouTube. A click sends `{type: "media", url}` to the
  service worker, which sends a `media` download with the tab's title (the app names the file after it,
  `AddDownloadViewModel.VideoName`) and shows the answer on the button. `storage.local.videoButton` (the popup) turns
  it off.
- Speed limits wait between reads with the stall timer switched off, so a low limit is never treated as a stall.
- Automatic decompression is disabled and `Accept-Encoding: identity` is sent, otherwise byte ranges are meaningless.

## Conventions

- Windows-first but portable: OS-specific features (tray, notifications, registry, native messaging host registration, start with Windows, shutdown when finished) go behind interfaces with only Windows implementations for now. No hard-coded `C:\` paths or `\` separators; use `Path` and `Environment.GetFolderPath`.
- Core library code uses `ConfigureAwait(false)` (the Avalonia UI will have a synchronisation context).
- Warnings are errors (`Directory.Build.props`). Keep the build clean.
- Build: `dotnet build`. Test: `dotnet test`. The extension's tests: `npm test` in `browser` (Node 22 or later). Run the app: `dotnet run --project src/FileDownloadr.App`. Try a download from
  the command line: `dotnet run --project src/FileDownloadr.Cli -- <url>` (a `.m3u8` or `.mpd` link is downloaded as a stream
  and remuxed; `--max-height 720` picks a smaller quality, `--record-seconds 30` stops a live recording, `--keep-format`
  saves the stream's own format, `--subtitles` / `--subtitles-srt` saves subtitles beside it). The app and the CLI share their data folder.
- App: the engine asks its questions (`WhenFileExists`, `ChooseStreamQuality`) from a background thread, so
  `AddDownloadViewModel` runs them on the UI thread it was started from (`OnUiAsync`); dialogs and bound properties
  must only be touched there. A stream's qualities are shown in the Add dialog and Add is clicked again to choose one
  (the command allows that second, concurrent execution).
- App: view models talk to windows, the clipboard and the file manager only through `IDialogs` (questions with
  several answers use `ChooseAsync`, shown by `ConfirmWindow` over the window in front, Cancel the default). Drop-down menus of
  choices (speed limits, downloads at once) are `MenuChoice` lists shown with the `ChoiceTemplate` and `ChoiceMenuItem`
  resources in MainWindow. Dialogs put their buttons in a `Border.dialogFooter`. The download lists' header and rows
  share a `DownloadColumns` (widths and sort, saved in settings) laid out by `Views/ColumnsPanel`. The lists are kept
  sorted by moving rows in the `ObservableCollection`; a ListBox deselects rows that move, so the view model keeps the
  selection while sorting and raises `Reordered` for the window to select them again. Only the first selected row is
  bound; the window reports the rest with `SetSelection`, and toolbar and row-menu actions use `SelectedDownloads` /
  the selection the row is part of. After changing a
  window, run the app tests and look at the screenshots in light and dark mode.
- App lifetime (`App.axaml.cs`): Avalonia's `TrayIcon` (portable) with a menu; closing the window hides it there
  (setting `CloseToTray`) and Exit saves the downloads, then shuts down (`ShutdownMode.OnExplicitShutdown`). `--tray`
  starts hidden (used when starting with Windows); a link argument opens Add Download. Only one copy runs per user
  (`SingleInstance`): a second one passes its arguments to the first over a named pipe and exits.
- On Windows the app and its tests target `net10.0-windows10.0.19041.0` (for WinRT toasts) and plain `net10.0`
  elsewhere; Windows-only code sits in `Platform/Windows` inside `#if WINDOWS`. Toasts work unpackaged by registering
  `HKCU\Software\Classes\AppUserModelId\FileDownloadr`; clicks are only handled while the app runs. Tests never
  sleep or shut down (FakePlatform), and registry tests use a key of their own, never the real `Run` key.
