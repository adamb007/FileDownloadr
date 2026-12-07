using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Storage;

namespace FileDownloadr.Core.Queue;

/// <summary>
/// The download queue: runs up to <see cref="MaxConcurrentDownloads"/> downloads at a time, in the order they
/// were added, and lets them be paused, resumed and removed. Saved downloads are loaded on start-up.
/// </summary>
/// <remarks>
/// <para>
/// Downloads that were running or waiting when the manager was closed (<see cref="DisposeAsync"/>) carry on
/// when it next starts. Downloads that were running when the app crashed or was killed are paused instead,
/// marked <see cref="DownloadItem.WasInterrupted"/>, so the user decides when to resume them.
/// </para>
/// <para>
/// Events are raised on background threads, one at a time and in order. Handlers must be quick and must not
/// wait for the UI thread (post to it instead), or the downloads raising them are held up.
/// </para>
/// </remarks>
public sealed class DownloadManager : IAsyncDisposable
{
    public const int DefaultMaxConcurrentDownloads = 3;

    private readonly DownloadEngine _engine;
    private readonly IDownloadHistory? _history;

    // Guards _entries, every entry's fields, _maxConcurrent, _started and _closing. Never held while calling
    // into the engine, a limiter, a cancellation token or an event handler, since those may run other code inline.
    private readonly Lock _lock = new();

    // Raises events one at a time, each with the latest snapshot. Taken before _lock, never inside it.
    private readonly Lock _eventLock = new();

    private readonly List<Entry> _entries = []; // In queue order.
    private int _maxConcurrent = DefaultMaxConcurrentDownloads;
    private bool _started;
    private bool _closing;

    private DownloadManager(DownloadEngine engine, IDownloadHistory? history)
    {
        _engine = engine;
        _history = history;
    }

    /// <summary>A download was added. Not raised for downloads loaded on start-up; read <see cref="Downloads"/>.</summary>
    public event EventHandler<DownloadItem>? DownloadAdded;

    /// <summary>A download's status or progress changed.</summary>
    public event EventHandler<DownloadItem>? DownloadChanged;

    /// <summary>A download was removed from the list.</summary>
    public event EventHandler<Guid>? DownloadRemoved;

    /// <summary>The most downloads that run at once; others wait their turn. Lowering it lets running ones finish.</summary>
    public int MaxConcurrentDownloads
    {
        get
        {
            lock (_lock)
                return _maxConcurrent;
        }
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            lock (_lock)
                _maxConcurrent = value;
            Pump();
        }
    }

    /// <summary>The overall speed limit for all downloads together, in bytes per second; 0 means unlimited.</summary>
    public long SpeedLimit
    {
        get => _engine.SpeedLimiter.BytesPerSecond;
        set => _engine.SpeedLimiter.BytesPerSecond = value;
    }

    /// <summary>Every download, in queue order.</summary>
    public IReadOnlyList<DownloadItem> Downloads
    {
        get
        {
            lock (_lock)
                return [.. _entries.Where(e => !e.Removing).Select(Snapshot)];
        }
    }

    /// <summary>
    /// Loads the saved downloads. Nothing starts until <see cref="Start"/> is called, so the caller can
    /// read <see cref="Downloads"/> and subscribe to the events first.
    /// </summary>
    /// <param name="history">
    /// Where finished downloads are kept, so they stay in the list after a restart until removed.
    /// Without one, they drop off the list when the manager is next loaded.
    /// </param>
    public static async Task<DownloadManager> LoadAsync(
        DownloadEngine engine,
        IDownloadHistory? history = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(engine);
        var manager = new DownloadManager(engine, history);

        if (history is not null)
        {
            foreach (var done in await history.LoadAsync(cancellationToken).ConfigureAwait(false))
                manager._entries.Add(Entry.ForCompleted(done));
        }

        foreach (var state in await engine.Store.LoadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            bool interrupted = state.Status == DownloadStatus.Downloading;
            if (interrupted)
            {
                // Still marked as downloading, so the app didn't get to pause it: it crashed or was killed.
                state.Status = DownloadStatus.Paused;
                await engine.Store.SaveAsync(state, cancellationToken).ConfigureAwait(false);
            }

            if (manager.Get(state.Id) is null)
                manager._entries.Add(new Entry(state) { WasInterrupted = interrupted });
        }

        return manager;
    }

    /// <summary>Starts running queued downloads.</summary>
    public void Start()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_closing, this);
            _started = true;
        }

        Pump();
    }

    public DownloadItem? Find(Guid id)
    {
        lock (_lock)
            return Get(id) is { } entry ? Snapshot(entry) : null;
    }

    /// <summary>
    /// Checks the file on the server and adds it to the end of the queue, or paused if <paramref name="start"/>
    /// is false. Throws <see cref="DownloadException"/> if the server can't be reached or refuses the file.
    /// </summary>
    public async Task<DownloadItem> AddAsync(
        DownloadRequest request,
        bool start = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfClosing();

        var state = await _engine.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        if (!start)
        {
            state.Status = DownloadStatus.Paused;
            await _engine.Store.SaveAsync(state, cancellationToken).ConfigureAwait(false);
        }

        var entry = new Entry(state);
        lock (_lock)
            _entries.Add(entry);

        Publish(entry, added: true);
        Pump();
        lock (_lock)
            return Snapshot(entry);
    }

    /// <summary>
    /// Pauses a queued or running download. The returned task completes once its connections have closed
    /// and its progress is saved. Does nothing if the download isn't queued or running.
    /// </summary>
    public async Task PauseAsync(Guid id)
    {
        Entry? entry;
        Task? run;
        CancellationTokenSource? cancel;
        DownloadState? toSave = null;
        lock (_lock)
        {
            entry = Get(id);
            if (entry is null || entry.Removing || entry.Status is not (DownloadStatus.Queued or DownloadStatus.Downloading))
                return;

            entry.Status = DownloadStatus.Paused;
            run = entry.Run;
            cancel = entry.Cancel;
            if (run is null)
                toSave = SnapshotStateForSaving(entry);
        }

        Publish(entry);
        Cancel(cancel);
        if (toSave is not null)
            await _engine.Store.SaveAsync(toSave).ConfigureAwait(false);
        if (run is not null)
            await run.ConfigureAwait(false);
    }

    /// <summary>Puts a paused or failed download back in the queue. Does nothing for other downloads.</summary>
    public async Task ResumeAsync(Guid id)
    {
        ThrowIfClosing();
        Entry? entry;
        DownloadState? toSave = null;
        lock (_lock)
        {
            entry = Get(id);
            if (entry is null || entry.Removing || entry.Status is not (DownloadStatus.Paused or DownloadStatus.Failed))
                return;

            entry.Status = DownloadStatus.Queued;
            entry.WasInterrupted = false;
            entry.Error = null;
            if (entry.Run is null)
                toSave = SnapshotStateForSaving(entry);
            // Otherwise it's still stopping; it's saved as queued and restarted once it has stopped.
        }

        if (toSave is not null)
            await _engine.Store.SaveAsync(toSave).ConfigureAwait(false);
        Publish(entry);
        Pump();
    }

    /// <summary>
    /// Stops recording a live stream and saves what has been recorded. A paused or failed recording is put back in the
    /// queue to be saved (nothing more is recorded). Does nothing for other downloads (streams not yet known to be live
    /// included), or once it has been asked.
    /// </summary>
    public async Task StopRecordingAsync(Guid id)
    {
        ThrowIfClosing();
        Entry? entry;
        CancellationTokenSource? stop;
        DownloadState? toSave = null;
        lock (_lock)
        {
            entry = Get(id);
            if (entry is null || entry.Removing || entry.State.Stream is null || !entry.IsLive || entry.RecordingStopped
                || entry.Status == DownloadStatus.Completed)
            {
                return;
            }

            entry.RecordingStopped = true;
            stop = entry.StopRecording;
            if (entry.Run is null)
            {
                // Saved, so it is saved rather than recorded further whenever it runs next.
                entry.State.Stream.StopRecording = true;
                if (entry.Status is DownloadStatus.Paused or DownloadStatus.Failed)
                {
                    entry.Status = DownloadStatus.Queued;
                    entry.WasInterrupted = false;
                    entry.Error = null;
                }

                toSave = SnapshotStateForSaving(entry);
            }
        }

        Cancel(stop);
        if (toSave is not null)
            await _engine.Store.SaveAsync(toSave).ConfigureAwait(false);
        Publish(entry);
        Pump();
    }

    public Task PauseAllAsync()
    {
        List<Guid> ids;
        lock (_lock)
            ids = [.. _entries.Select(e => e.State.Id)];
        return Task.WhenAll(ids.Select(PauseAsync));
    }

    /// <summary>Puts every paused or failed download back in the queue, keeping their order.</summary>
    public async Task ResumeAllAsync()
    {
        List<Guid> ids;
        lock (_lock)
            ids = [.. _entries.Select(e => e.State.Id)];
        foreach (var id in ids)
            await ResumeAsync(id).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes a download from the list. An unfinished download is stopped and cancelled: its partial file and
    /// saved progress are deleted. A finished file is kept.
    /// </summary>
    public async Task RemoveAsync(Guid id)
    {
        Entry? entry;
        Task? run;
        CancellationTokenSource? cancel;
        bool completed;
        lock (_lock)
        {
            entry = Get(id);
            if (entry is null || entry.Removing)
                return;

            entry.Removing = true;
            completed = entry.Status == DownloadStatus.Completed;
            if (!completed)
                entry.Status = DownloadStatus.Paused; // If deleting fails, it stays in the list, paused.
            run = entry.Run;
            cancel = entry.Cancel;
        }

        Cancel(cancel);
        if (run is not null)
            await run.ConfigureAwait(false);

        lock (_lock)
            completed = entry.Status == DownloadStatus.Completed; // It may have finished while stopping.

        try
        {
            if (completed)
            {
                if (_history is not null)
                    await _history.RemoveAsync([id]).ConfigureAwait(false);
            }
            else
            {
                await _engine.RemoveAsync(entry.State).ConfigureAwait(false);
            }
        }
        catch
        {
            lock (_lock)
                entry.Removing = false;
            Publish(entry);
            throw;
        }

        RemoveFromList([entry]);
        Pump();
    }

    /// <summary>Removes every finished download from the list. The files are kept.</summary>
    public async Task ClearCompletedAsync()
    {
        List<Entry> done;
        lock (_lock)
        {
            done = [.. _entries.Where(e => e.Status == DownloadStatus.Completed && !e.Removing)];
            foreach (var entry in done)
                entry.Removing = true;
        }

        if (done.Count == 0)
            return;

        try
        {
            if (_history is not null)
                await _history.RemoveAsync([.. done.Select(e => e.State.Id)]).ConfigureAwait(false);
        }
        catch
        {
            lock (_lock)
            {
                foreach (var entry in done)
                    entry.Removing = false;
            }

            throw;
        }

        RemoveFromList(done);
    }

    private void RemoveFromList(IReadOnlyList<Entry> entries)
    {
        foreach (var entry in entries)
        {
            lock (_eventLock)
            {
                lock (_lock)
                    _entries.Remove(entry);
                DownloadRemoved?.Invoke(this, entry.State.Id);
            }
        }
    }

    /// <summary>Sets a speed limit for one download, in bytes per second; 0 means unlimited. Kept across restarts.</summary>
    public async Task SetSpeedLimitAsync(Guid id, long bytesPerSecond)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bytesPerSecond);
        Entry? entry;
        DownloadState? toSave = null;
        lock (_lock)
        {
            entry = Get(id);
            if (entry is null || entry.Removing || entry.Status == DownloadStatus.Completed)
                return;

            // A running download saves its state regularly, so this gets saved with it.
            entry.State.SpeedLimit = bytesPerSecond;
            if (entry.Run is null)
                toSave = SnapshotStateForSaving(entry);
        }

        entry.Limiter.BytesPerSecond = bytesPerSecond;
        if (toSave is not null)
            await _engine.Store.SaveAsync(toSave).ConfigureAwait(false);
        Publish(entry);
    }

    /// <summary>
    /// Stops all downloads, saving them so they carry on next time, and waits for them to finish stopping.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        List<(Task Run, CancellationTokenSource? Cancel)> running;
        lock (_lock)
        {
            _closing = true;
            running = [.. _entries.Where(e => e.Run is not null).Select(e => (e.Run!, e.Cancel))];
        }

        foreach (var (_, cancel) in running)
            Cancel(cancel);
        await Task.WhenAll(running.Select(r => r.Run)).ConfigureAwait(false);
    }

    // ---- Running downloads ------------------------------------------------------------------

    /// <summary>Starts queued downloads, in order, while there are free slots.</summary>
    private void Pump()
    {
        List<Entry> started = [];
        lock (_lock)
        {
            if (!_started || _closing)
                return;

            // Downloads still stopping hold their slot until they have stopped.
            int running = _entries.Count(e => e.Run is not null);
            foreach (var entry in _entries)
            {
                if (running >= _maxConcurrent)
                    break;
                if (entry.Status != DownloadStatus.Queued || entry.Run is not null || entry.Removing)
                    continue;

                entry.Status = DownloadStatus.Downloading;
                entry.WasInterrupted = false;
                entry.Error = null;
                entry.Cancel = new CancellationTokenSource();
                entry.StopRecording = new CancellationTokenSource();
                if (entry.RecordingStopped)
                    entry.StopRecording.Cancel();
                var (token, stop) = (entry.Cancel.Token, entry.StopRecording.Token);
                entry.Run = Task.Run(() => RunAsync(entry, stop, token), CancellationToken.None);
                running++;
                started.Add(entry);
            }
        }

        foreach (var entry in started)
            Publish(entry);
    }

    private async Task RunAsync(Entry entry, CancellationToken stopRecording, CancellationToken cancellationToken)
    {
        DownloadResult result;
        try
        {
            result = await _engine
                .RunAsync(entry.State, new EntryProgress(this, entry), entry.Limiter, stopRecording, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The engine reports download problems in its result, so this is something like the disk failing.
            result = new DownloadResult(entry.State.Id, DownloadStatus.Failed, null, ex.Message);
        }

        DownloadState? toSave = null;
        CompletedDownload? finished = null;
        lock (_lock)
        {
            entry.Run = null;
            entry.Cancel?.Dispose();
            entry.Cancel = null;
            entry.StopRecording?.Dispose();
            entry.StopRecording = null;
            entry.BytesPerSecond = 0;
            entry.ActiveConnections = 0;
            entry.Stage = null;
            entry.JoinedFraction = null;
            entry.IsLive |= entry.State.Stream?.IsLive == true;
            entry.DownloadedBytes = entry.State.DownloadedBytes;
            entry.TotalBytes = entry.State.TotalLength;
            entry.Error = result.Error;
            entry.FinalPath = result.FinalPath;

            if (result.Status is DownloadStatus.Completed or DownloadStatus.Failed)
                entry.Status = result.Status;
            else if (entry.Status == DownloadStatus.Downloading)
                entry.Status = DownloadStatus.Queued; // Stopped by DisposeAsync rather than paused: carry on next time.

            // The engine saved it as paused; save what it should be instead (queued, if it was resumed while stopping).
            if (!entry.Removing && entry.Status != result.Status && entry.Status is DownloadStatus.Queued)
                toSave = SnapshotStateForSaving(entry);

            // Recording was stopped as it was pausing: save that, so it is saved rather than recorded further.
            if (!entry.Removing && entry.RecordingStopped && entry.State.Stream is { StopRecording: false } stream
                && entry.Status != DownloadStatus.Completed)
            {
                stream.StopRecording = true;
                toSave = SnapshotStateForSaving(entry);
            }

            if (entry.Status == DownloadStatus.Completed)
            {
                entry.CompletedAt = DateTimeOffset.UtcNow;
                if (_history is not null)
                    finished = ToCompletedDownload(entry);
            }
        }

        try
        {
            if (toSave is not null)
                await _engine.Store.SaveAsync(toSave).ConfigureAwait(false);
            if (finished is not null)
                await _history!.AddAsync(finished).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Only the status is lost (it'll show as paused next time), or a finished download drops off the list.
        }
        finally
        {
            Publish(entry);
            Pump();
        }
    }

    private void ReportProgress(Entry entry, DownloadProgress progress)
    {
        lock (_lock)
        {
            entry.DownloadedBytes = progress.DownloadedBytes;
            entry.TotalBytes = progress.TotalBytes;
            entry.BytesPerSecond = progress.BytesPerSecond;
            entry.ActiveConnections = progress.ActiveConnections;
            entry.Stage = progress.Stage;
            entry.JoinedFraction = progress.JoinedFraction;
            entry.IsLive |= progress.Stage == StreamStage.Recording;
        }

        Publish(entry);
    }

    // ---- Helpers ----------------------------------------------------------------------------

    private Entry? Get(Guid id) => _entries.Find(e => e.State.Id == id);

    private void ThrowIfClosing()
    {
        lock (_lock)
            ObjectDisposedException.ThrowIf(_closing, this);
    }

    /// <summary>A copy to save, with the manager's status. Only called under the lock, while the download isn't running.</summary>
    private static DownloadState SnapshotStateForSaving(Entry entry)
    {
        entry.State.Status = entry.Status;
        return entry.State.Clone();
    }

    private static void Cancel(CancellationTokenSource? cancel)
    {
        try
        {
            cancel?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // It finished in the meantime.
        }
    }

    private void Publish(Entry entry, bool added = false)
    {
        lock (_eventLock)
        {
            DownloadItem item;
            lock (_lock)
                item = Snapshot(entry);
            (added ? DownloadAdded : DownloadChanged)?.Invoke(this, item);
        }
    }

    private static DownloadItem Snapshot(Entry entry) => new()
    {
        Id = entry.State.Id,
        Url = entry.State.Url,
        FileName = entry.State.FileName,
        DestinationDirectory = entry.State.DestinationDirectory,
        Status = entry.Status,
        DownloadedBytes = entry.DownloadedBytes,
        TotalBytes = entry.TotalBytes,
        BytesPerSecond = entry.Status == DownloadStatus.Downloading ? entry.BytesPerSecond : 0,
        ActiveConnections = entry.Status == DownloadStatus.Downloading ? entry.ActiveConnections : 0,
        SupportsResume = entry.State.SupportsRanges || entry.State.Stream is not null,
        SpeedLimit = entry.Limiter.BytesPerSecond,
        WasInterrupted = entry.WasInterrupted,
        Error = entry.Error,
        FinalPath = entry.FinalPath,
        CreatedAt = entry.State.CreatedAt,
        CompletedAt = entry.CompletedAt,
        Stream = entry.State.Stream is { } stream
            ? new StreamDetails
            {
                Height = stream.Height,
                FrameRate = stream.FrameRate,
                AudioOnly = stream.AudioOnly,
                IsLive = entry.IsLive,
                Stage = entry.Status == DownloadStatus.Downloading ? entry.Stage : null,
                JoinedFraction = entry.Status == DownloadStatus.Downloading ? entry.JoinedFraction : null,
                RecordingStopped = entry.RecordingStopped,
                Output = stream.Output,
            }
            : null,
    };

    private static CompletedDownload ToCompletedDownload(Entry entry) => new()
    {
        Id = entry.State.Id,
        Url = entry.State.Url,
        FileName = entry.State.FileName,
        DestinationDirectory = entry.State.DestinationDirectory,
        FinalPath = entry.FinalPath ?? Path.Combine(entry.State.DestinationDirectory, entry.State.FileName),
        Size = entry.TotalBytes ?? entry.DownloadedBytes,
        CreatedAt = entry.State.CreatedAt,
        CompletedAt = entry.CompletedAt ?? DateTimeOffset.UtcNow,
    };

    /// <summary>One download and what the manager knows about it. Fields are guarded by the manager's lock.</summary>
    private sealed class Entry(DownloadState state)
    {
        /// <summary>A finished download from the history. Its state only has what the list shows.</summary>
        public static Entry ForCompleted(CompletedDownload done) => new(new DownloadState
        {
            Id = done.Id,
            Url = done.Url,
            FileName = done.FileName,
            DestinationDirectory = done.DestinationDirectory,
            TempFilePath = "",
            TotalLength = done.Size,
            Status = DownloadStatus.Completed,
            FinalPath = done.FinalPath,
            CreatedAt = done.CreatedAt,
        })
        {
            DownloadedBytes = done.Size,
            CompletedAt = done.CompletedAt,
        };

        public DateTimeOffset? CompletedAt { get; set; }

        public DownloadState State { get; } = state;

        public SpeedLimiter Limiter { get; } = new(state.SpeedLimit);

        public DownloadStatus Status { get; set; } = state.Status;

        public bool WasInterrupted { get; set; }

        public bool Removing { get; set; }

        public Task? Run { get; set; }

        public CancellationTokenSource? Cancel { get; set; }

        /// <summary>Cancelled to stop recording a live stream while it runs.</summary>
        public CancellationTokenSource? StopRecording { get; set; }

        /// <summary>For a stream: recording has been stopped (it may not have finished saving yet).</summary>
        public bool RecordingStopped { get; set; } = state.Stream?.StopRecording == true;

        public bool IsLive { get; set; } = state.Stream?.IsLive == true;

        public StreamStage? Stage { get; set; }

        public double? JoinedFraction { get; set; }

        // The state itself is only read while the download isn't running; progress reports keep these current.
        public long DownloadedBytes { get; set; } = state.DownloadedBytes;

        public long? TotalBytes { get; set; } = state.TotalLength;

        public double BytesPerSecond { get; set; }

        public int ActiveConnections { get; set; }

        public string? Error { get; set; } = state.Error;

        public string? FinalPath { get; set; } = state.FinalPath;
    }

    private sealed class EntryProgress(DownloadManager manager, Entry entry) : IProgress<DownloadProgress>
    {
        public void Report(DownloadProgress value) => manager.ReportProgress(entry, value);
    }
}
