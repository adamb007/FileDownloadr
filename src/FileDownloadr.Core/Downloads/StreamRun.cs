using System.Diagnostics;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Dash;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Mp4;
using FileDownloadr.Core.Streams.Subtitles;

namespace FileDownloadr.Core.Downloads;

/// <summary>
/// One execution of a stream download: fetches its pieces into its work folder (keeping those an earlier run saved),
/// joins them into one file (remuxing, never re-encoding) and moves that into place. Cancelling pauses; stopping the
/// recording saves a live stream as recorded so far. Every piece passes the content-protection check as it is saved
/// and again as it is joined (CLAUDE.md, rule 1).
/// </summary>
internal sealed class StreamRun
{
    private readonly DownloadEngine _engine;
    private readonly DownloadState _state;
    private readonly StreamDownload _stream;
    private readonly IProgress<DownloadProgress>? _progress;
    private readonly SpeedLimiter? _downloadLimiter;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    // Guards _state (and _stream within it) while the run changes it, and the progress fields below.
    private readonly Lock _gate = new();
    private long _savedBefore;
    private long _bytesThisRun;
    private StreamStage _stage;
    private double _joined;
    private long _lastBytes;
    private TimeSpan _lastTime;
    private double _speed;

    // Taken while reporting, so reports from the timer and from a change of stage arrive in order.
    private readonly Lock _reporting = new();

    public StreamRun(DownloadEngine engine, DownloadState state, IProgress<DownloadProgress>? progress, SpeedLimiter? downloadLimiter)
    {
        _engine = engine;
        _state = state;
        _stream = state.Stream ?? throw new ArgumentException("The download isn't a stream.", nameof(state));
        _progress = progress;
        _downloadLimiter = downloadLimiter;
    }

    public async Task<DownloadResult> ExecuteAsync(CancellationToken stopRecording, CancellationToken ct)
    {
        if (_state.Status == DownloadStatus.Completed)
            return Result();

        lock (_gate)
        {
            _state.Status = DownloadStatus.Downloading;
            _state.Error = null;
            _stage = _stream.IsLive ? StreamStage.Recording : StreamStage.Downloading;
        }

        ReportNow();
        using var reporting = new CancellationTokenSource();
        var reporter = ReportLoopAsync(reporting.Token);
        try
        {
            await SaveAsync().ConfigureAwait(false);
            string work = _engine.StreamFolder(_state.Id);
            long before = SavedBytes(work);
            lock (_gate)
                _savedBefore = before;

            var download = await DownloadAsync(work, stopRecording, ct).ConfigureAwait(false);
            lock (_gate)
            {
                _stage = StreamStage.Joining;
                _stream.IsLive |= download.WasLive;
            }

            ReportNow();
            await SaveAsync().ConfigureAwait(false); // A pause while joining needs nothing fetched again.
            string path = await FinishAsync(download, ct).ConfigureAwait(false);
            long size = new FileInfo(path).Length;
            lock (_gate)
            {
                _state.FinalPath = path;
                _state.TotalLength = size;
                _stream.SavedBytes = size;
                _state.Status = DownloadStatus.Completed;
            }

            await StopAsync(reporting, reporter).ConfigureAwait(false); // Before deleting, so nothing saves it again.
            await _engine.Store.DeleteAsync(_state.Id).ConfigureAwait(false);
            DeleteQuietly(work);
            _progress?.Report(new DownloadProgress(_state.Id, size, size, 0, 0));
            return Result();
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            await StopAsync(reporting, reporter).ConfigureAwait(false); // So no earlier snapshot is saved over this one.
            lock (_gate)
            {
                _state.Status = DownloadStatus.Paused;
                _stream.StopRecording |= stopRecording.IsCancellationRequested;
            }

            await SaveAsync().ConfigureAwait(false);
            return Result();
        }
        catch (Exception ex)
        {
            await StopAsync(reporting, reporter).ConfigureAwait(false);
            lock (_gate)
            {
                _state.Status = DownloadStatus.Failed;
                _state.Error = ex is DownloadException ? ex.Message : $"The stream couldn't be saved: {ex.Message}";
            }

            await SaveAsync().ConfigureAwait(false);
            return Result();
        }
        finally
        {
            await StopAsync(reporting, reporter).ConfigureAwait(false);
        }
    }

    private async Task<SavedStream> DownloadAsync(string work, CancellationToken stopRecording, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(stopRecording);
        if (_stream.StopRecording)
            await stop.CancelAsync().ConfigureAwait(false); // Stopped earlier: pick up what is listed, then join.

        SavedStream result;
        if (_stream.Format == StreamFormat.Dash)
        {
            var downloader = new DashDownloader(_engine, _state.Headers, _state.MaxConnections, _downloadLimiter)
            {
                ReloadInterval = _engine.StreamReloadInterval,
                Clock = _engine.StreamClock,
            };
            var plan = new DashStreamPlan
            {
                Manifest = _stream.Playlist,
                Main = _stream.Representation ?? throw new DownloadException("The stream's saved state doesn't say which quality to download."),
                Audio = _stream.AudioRepresentation,
                Subtitles = WantedSubtitles,
            };
            result = await downloader.DownloadAsync(plan, work, new Fetching(this), stop.Token, ct).ConfigureAwait(false);
        }
        else
        {
            var downloader = new HlsDownloader(_engine, _state.Headers, _state.MaxConnections, _downloadLimiter)
            {
                ReloadInterval = _engine.StreamReloadInterval,
            };
            var plan = new HlsStreamPlan { Playlist = _stream.Playlist, AudioPlaylist = _stream.AudioPlaylist, Subtitles = WantedSubtitles };
            result = await downloader.DownloadAsync(plan, work, new Fetching(this), stop.Token, ct).ConfigureAwait(false);
        }

        lock (_gate)
            _stream.StopRecording |= stop.IsCancellationRequested;
        return result;
    }

    /// <summary>
    /// Makes the finished file from the pieces (remuxed, or joined as they are) and moves it into place, with any
    /// separate audio file and any subtitles beside it. Returns where the main file went.
    /// </summary>
    private async Task<string> FinishAsync(SavedStream download, CancellationToken ct)
    {
        var subtitles = await WriteSubtitlesAsync(download, ct).ConfigureAwait(false);
        string path;
        if (_stream.Output != StreamOutput.Original)
        {
            var container = await StreamRemuxer.RemuxAsync(download, _state.TempFilePath, new Joining(this), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            UseExtension(container.FileExtension());
            path = FinishedFiles.MoveIntoPlace(_state);
        }
        else
        {
            var files = await StreamJoiner.JoinAsync(download, _state.TempFilePath, new Joining(this), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            UseExtension(files[0].Extension);
            path = FinishedFiles.MoveIntoPlace(_state);
            foreach (var audio in files.Skip(1))
                FinishedFiles.MoveBeside(audio.Path, path, audio.Extension);
        }

        foreach (var subtitle in subtitles)
            FinishedFiles.MoveBeside(subtitle.Path, path, subtitle.Suffix);
        return path;
    }

    /// <summary>The subtitle tracks to fetch: none unless the user asked for subtitles.</summary>
    private IReadOnlyList<StreamSubtitleTrack> WantedSubtitles =>
        _stream.SubtitleOutput == SubtitleOutput.None ? [] : _stream.Subtitles;

    /// <summary>Writes the subtitles (when wanted) into the work folder, ready to go beside the video.</summary>
    private async Task<IReadOnlyList<SubtitleFile>> WriteSubtitlesAsync(SavedStream download, CancellationToken ct) =>
        _stream.SubtitleOutput == SubtitleOutput.None
            ? []
            : await SubtitleWriter.WriteAllAsync(download, _stream.SubtitleOutput, _stream.Format == StreamFormat.Dash,
                _engine.StreamFolder(_state.Id), ct).ConfigureAwait(false);

    /// <summary>
    /// Names the file for the format it turned out to have, when that isn't the one guessed when it was added. The
    /// user's choice to replace a file of the name guessed then doesn't carry over to another file.
    /// </summary>
    private void UseExtension(string extension)
    {
        if (string.Equals(Path.GetExtension(_state.FileName), extension, StringComparison.OrdinalIgnoreCase))
            return;
        lock (_gate)
        {
            _state.FileName = Path.ChangeExtension(_state.FileName, extension);
            _state.ContentType = DownloadEngine.StreamContentType(extension);
            _state.ReplaceExisting = false;
        }
    }

    /// <summary>Bytes of the pieces already in the work folder.</summary>
    private static long SavedBytes(string work) =>
        Directory.Exists(work)
            ? Directory.EnumerateFiles(work, "*.seg", SearchOption.AllDirectories).Sum(path => new FileInfo(path).Length)
            : 0;

    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left in the temporary folder; the file itself is saved.
        }
    }

    private DownloadResult Result()
    {
        lock (_gate)
        {
            return new DownloadResult(_state.Id, _state.Status, _state.FinalPath, _state.Error)
            {
                BytesDownloaded = _bytesThisRun,
                Elapsed = _clock.Elapsed,
            };
        }
    }

    private async Task SaveAsync()
    {
        DownloadState snapshot;
        lock (_gate)
            snapshot = _state.Clone();
        await _engine.Store.SaveAsync(snapshot).ConfigureAwait(false);
    }

    private static async Task StopAsync(CancellationTokenSource reporting, Task reporter)
    {
        await reporting.CancelAsync().ConfigureAwait(false);
        await reporter.ConfigureAwait(false);
    }

    private void OnFetched(StreamFetchProgress progress)
    {
        bool startedRecording = false;
        lock (_gate)
        {
            // Reports from pieces fetched at once can arrive out of order: never go backwards.
            _bytesThisRun = Math.Max(_bytesThisRun, progress.BytesDownloaded);
            _stream.SavedBytes = _savedBefore + _bytesThisRun;
            _stream.SegmentsDone = Math.Max(_stream.SegmentsDone, progress.SegmentsDone);
            _stream.SegmentsKnown = Math.Max(_stream.SegmentsKnown, progress.SegmentsKnown);
            if (progress.IsLive)
            {
                _stream.IsLive = true;
                startedRecording = _stage == StreamStage.Downloading;
                if (startedRecording)
                    _stage = StreamStage.Recording;
            }

            // How big it will be, worked out from how big the pieces so far are; unknowable while recording.
            _state.TotalLength = !_stream.IsLive && progress.Fraction is > 0 and var fraction
                ? (long)Math.Ceiling(_stream.SavedBytes / fraction)
                : null;
        }

        if (startedRecording)
            ReportNow();
    }

    /// <summary>
    /// Reports what it is doing now. Called on every tick (which also works out the speed) and straight away when what
    /// it is doing changes, so a short stage is never missed; one at a time, so they arrive in order.
    /// </summary>
    private void ReportNow(bool tick = false)
    {
        if (_progress is null)
            return;
        lock (_reporting)
        {
            DownloadProgress report;
            lock (_gate)
            {
                var now = _clock.Elapsed;
                if (tick)
                {
                    double instant = (_bytesThisRun - _lastBytes) / Math.Max(0.001, (now - _lastTime).TotalSeconds);
                    _speed = _speed == 0 ? instant : _speed * 0.7 + instant * 0.3; // Smoothed.
                    (_lastBytes, _lastTime) = (_bytesThisRun, now);
                }

                bool joining = _stage == StreamStage.Joining;
                report = new DownloadProgress(
                    _state.Id,
                    _stream.SavedBytes,
                    joining ? _stream.SavedBytes : _state.TotalLength,
                    joining ? 0 : _speed,
                    joining ? 0 : Math.Min(_state.MaxConnections, Math.Max(0, _stream.SegmentsKnown - _stream.SegmentsDone)))
                {
                    Stage = _stage,
                    JoinedFraction = joining ? _joined : null,
                };
            }

            _progress.Report(report);
        }
    }

    /// <summary>Reports progress every <see cref="DownloadEngineOptions.ProgressInterval"/>, and saves it every
    /// <see cref="DownloadEngineOptions.StateSaveInterval"/>.</summary>
    private async Task ReportLoopAsync(CancellationToken ct)
    {
        var options = _engine.Options;
        using var timer = new PeriodicTimer(options.ProgressInterval);
        var lastSave = TimeSpan.Zero;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                ReportNow(tick: true);
                if (_clock.Elapsed - lastSave >= options.StateSaveInterval)
                {
                    lastSave = _clock.Elapsed;
                    try
                    {
                        await SaveAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Try again next time; the download itself is unaffected.
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private sealed class Fetching(StreamRun run) : IProgress<StreamFetchProgress>
    {
        public void Report(StreamFetchProgress value) => run.OnFetched(value);
    }

    private sealed class Joining(StreamRun run) : IProgress<double>
    {
        public void Report(double value)
        {
            lock (run._gate)
                run._joined = value;
        }
    }
}
