using System.Buffers;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.ExceptionServices;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Http;

namespace FileDownloadr.Core.Downloads;

/// <summary>One execution of a download, from start/resume until it completes, pauses or fails.</summary>
internal sealed class DownloadRun
{
    private readonly DownloadEngine _engine;
    private readonly DownloadEngineOptions _options;
    private readonly DownloadState _state;
    private readonly IProgress<DownloadProgress>? _progress;
    private readonly SpeedLimiter? _downloadLimiter;

    // Guards _state.Segments, segment fields, _state.TotalLength, _active and _liveWorkers.
    private readonly Lock _gate = new();
    private readonly HashSet<SegmentState> _active = [];
    private int _liveWorkers;
    private readonly SemaphoreSlim _saveLock = new(1, 1);

    private FileStream? _file;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private long _bytesThisRun;
    private int _activeConnections;

    public DownloadRun(
        DownloadEngine engine,
        DownloadState state,
        IProgress<DownloadProgress>? progress,
        SpeedLimiter? downloadLimiter)
    {
        _engine = engine;
        _options = engine.Options;
        _state = state;
        _progress = progress;
        _downloadLimiter = downloadLimiter;
    }

    public async Task<DownloadResult> ExecuteAsync(CancellationToken ct)
    {
        if (_state.Status == DownloadStatus.Completed)
            return Result();

        _state.Status = DownloadStatus.Downloading;
        _state.Error = null;

        bool restartPending = false;
        bool restarted = false;
        while (true)
        {
            try
            {
                if (restartPending)
                {
                    restartPending = false;
                    await RestartAsync(ct).ConfigureAwait(false);
                }

                await SaveCheckpointAsync(flush: false).ConfigureAwait(false);
                await PrepareForResumeAsync(ct).ConfigureAwait(false);
                await DownloadAsync(ct).ConfigureAwait(false);
                await CompleteAsync().ConfigureAwait(false);
                return Result();
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                _state.Status = DownloadStatus.Paused;
                await SaveCheckpointAsync(flush: false).ConfigureAwait(false);
                return Result();
            }
            catch (ResourceChangedException) when (!restarted)
            {
                restarted = true;
                restartPending = true;
            }
            catch (Exception ex)
            {
                _state.Status = DownloadStatus.Failed;
                _state.Error = ex.Message;
                await SaveCheckpointAsync(flush: false).ConfigureAwait(false);
                return Result();
            }
        }
    }

    private DownloadResult Result() => new(_state.Id, _state.Status, _state.FinalPath, _state.Error)
    {
        BytesDownloaded = Interlocked.Read(ref _bytesThisRun),
        Elapsed = _clock.Elapsed,
    };

    // ---- Resume / restart -------------------------------------------------------------------

    private async Task PrepareForResumeAsync(CancellationToken ct)
    {
        long downloaded;
        lock (_gate)
            downloaded = _state.DownloadedBytes;

        // Single-stream downloads always start from zero, so there's nothing to validate.
        if (downloaded == 0 || !_state.SupportsRanges)
            return;

        var temp = new FileInfo(_state.TempFilePath);
        if (!temp.Exists || temp.Length != _state.TotalLength)
        {
            // The partial file was deleted or damaged: keep the plan but start the data again.
            lock (_gate)
            {
                foreach (var segment in _state.Segments)
                    segment.Downloaded = 0;
            }

            return;
        }

        var info = await ProbeWithRetriesAsync(ct).ConfigureAwait(false);
        if (HasChanged(info))
            throw new ResourceChangedException("The file on the server has changed since this download started.");
    }

    private bool HasChanged(ResourceInfo info)
    {
        if (!info.SupportsRanges || info.Length != _state.TotalLength)
            return true;
        if (_state.ETag is not null && info.ETag is not null)
            return _state.ETag != info.ETag;
        return _state.LastModified is not null && info.LastModified is not null && _state.LastModified != info.LastModified;
    }

    private async Task RestartAsync(CancellationToken ct)
    {
        var info = await ProbeWithRetriesAsync(ct).ConfigureAwait(false);
        lock (_gate)
            _engine.ApplyResourceInfo(_state, info);
        File.Delete(_state.TempFilePath);
    }

    /// <summary>Re-checks the file on the server, retrying temporary failures like a segment would.</summary>
    private async Task<ResourceInfo> ProbeWithRetriesAsync(CancellationToken ct)
    {
        int failures = 0;
        while (true)
        {
            try
            {
                return await _engine.ProbeAsync(_state.Url, _state.Headers, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                failures++;
                if (failures > _options.MaxRetries)
                    throw GiveUp(ex);
                await Task.Delay(RetryDelay(failures, ex), ct).ConfigureAwait(false);
            }
        }
    }

    // ---- Main download ----------------------------------------------------------------------

    private async Task DownloadAsync(CancellationToken ct)
    {
        var file = new FileStream(
            _state.TempFilePath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read,
            bufferSize: 0, FileOptions.Asynchronous);
        _file = file;

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task saver = Task.CompletedTask;
        Task reporter = Task.CompletedTask;
        try
        {
            if (_state.SupportsRanges && file.Length != _state.TotalLength)
                file.SetLength(_state.TotalLength!.Value);

            saver = PeriodicSaveAsync(runCts.Token);
            reporter = ReportProgressLoopAsync(runCts.Token);

            if (_state.SupportsRanges)
                await RunSegmentedAsync(runCts.Token).ConfigureAwait(false);
            else
                await RunSingleStreamAsync(runCts.Token).ConfigureAwait(false);
        }
        finally
        {
            await runCts.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(saver, reporter).ConfigureAwait(false);
            try
            {
                file.Flush(flushToDisk: true);
            }
            catch (IOException)
            {
                // Nothing more we can do; resume will re-validate the file.
            }

            await file.DisposeAsync().ConfigureAwait(false);
            _file = null;
        }
    }

    private async Task RunSegmentedAsync(CancellationToken ct)
    {
        using var workersCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? firstError = null;
        lock (_gate)
            _liveWorkers = _state.MaxConnections;

        var workers = Enumerable.Range(0, _state.MaxConnections).Select(_ => Task.Run(async () =>
        {
            try
            {
                await WorkerLoopAsync(workersCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (workersCts.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                // One fatal error stops every connection.
                Interlocked.CompareExchange(ref firstError, ex, null);
                await workersCts.CancelAsync().ConfigureAwait(false);
            }
        }, CancellationToken.None));

        await Task.WhenAll(workers).ConfigureAwait(false);

        ct.ThrowIfCancellationRequested();
        if (firstError is not null)
            ExceptionDispatchInfo.Throw(firstError);
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var segment = AcquireSegment();
            if (segment is null)
                return;

            bool retired = false;
            try
            {
                retired = !await DownloadSegmentAsync(segment, ct).ConfigureAwait(false);
            }
            finally
            {
                // A retired worker has already handed the segment back, and another worker may own it now.
                if (!retired)
                {
                    lock (_gate)
                        _active.Remove(segment);
                }
            }

            if (retired)
                return;
        }
    }

    /// <summary>
    /// Takes an unstarted segment, or splits the largest in-progress one (dynamic segmentation).
    /// Returns null when there's nothing left to do, and the worker then stops.
    /// </summary>
    private SegmentState? AcquireSegment()
    {
        lock (_gate)
        {
            foreach (var segment in _state.Segments)
            {
                if (segment.Remaining > 0 && _active.Add(segment))
                    return segment;
            }

            SegmentState? largest = null;
            foreach (var segment in _active)
            {
                if (largest is null || segment.Remaining > largest.Remaining)
                    largest = segment;
            }

            if (largest is not null && SegmentPlanner.TrySplit(largest, _options.MinSegmentSize) is { } tail)
            {
                _state.Segments.Add(tail);
                _active.Add(tail);
                return tail;
            }

            // Counted down under the same lock as TryRetire, so a worker can't retire and leave its
            // segment behind just as the last other worker decides there's nothing left and stops.
            _liveWorkers--;
            return null;
        }
    }

    /// <summary>
    /// Stops this connection and hands its segment back for the others, unless it's the last one left.
    /// Used when the server limits connections, so the download carries on with fewer instead of failing.
    /// </summary>
    private bool TryRetire(SegmentState segment)
    {
        lock (_gate)
        {
            if (_liveWorkers <= 1)
                return false;
            _liveWorkers--;
            _active.Remove(segment);
            return true;
        }
    }

    /// <returns>True when the segment is finished; false if this connection retired and handed it back.</returns>
    private async Task<bool> DownloadSegmentAsync(SegmentState segment, CancellationToken ct)
    {
        int failures = 0;
        while (true)
        {
            long from, to;
            lock (_gate)
            {
                if (segment.Remaining <= 0)
                    return true;
                from = segment.NextOffset;
                to = segment.End;
            }

            try
            {
                await FetchRangeAsync(segment, from, to, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                bool progressed;
                lock (_gate)
                    progressed = segment.NextOffset > from;

                // Only consecutive failures without progress count towards giving up.
                failures = progressed ? 1 : failures + 1;
                bool exhausted = failures > _options.MaxRetries;

                // 429 means "too many connections": retrying at full strength just gets refused again.
                // Either way, while other connections are still working, drop this one rather than the download.
                if ((exhausted || IsTooManyRequests(ex)) && TryRetire(segment))
                    return false;
                if (exhausted)
                    throw GiveUp(ex);

                await Task.Delay(RetryDelay(failures, ex), ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsTooManyRequests(Exception ex) =>
        ex is DownloadException { StatusCode: (int)HttpStatusCode.TooManyRequests };

    private async Task FetchRangeAsync(SegmentState segment, long from, long to, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_options.StallTimeout);

        using var request = HttpRequests.Create(_state.Url, _state.Headers);
        request.Headers.Range = new RangeHeaderValue(from, to);
        HttpRequests.AddIfRange(request, _state.ETag, _state.LastModified);

        using var response = await _engine.Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token)
            .ConfigureAwait(false);

        if (response.StatusCode == HttpStatusCode.OK)
            throw new ResourceChangedException("The server stopped honouring range requests, or the file changed.");
        if (response.StatusCode != HttpStatusCode.PartialContent)
            throw HttpRequests.ToException(response);

        var range = response.Content.Headers.ContentRange;
        if (range is null || range.From != from)
            throw new DownloadException("The server returned an unexpected byte range.", isTransient: true);
        if (range.Length is long total && total != _state.TotalLength)
            throw new ResourceChangedException("The file size on the server has changed.");

        var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
            await CopyBodyAsync(body, segment, from, readUntilEndOfStream: false, stall, ct).ConfigureAwait(false);
    }

    private async Task RunSingleStreamAsync(CancellationToken ct)
    {
        var segment = _state.Segments[0];
        int failures = 0;
        while (true)
        {
            // Without range support a broken connection means starting again from the beginning.
            lock (_gate)
            {
                segment.Downloaded = 0;
                segment.End = (_state.TotalLength ?? long.MaxValue) - 1;
            }

            _file!.SetLength(0);

            try
            {
                await FetchWholeAsync(segment, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsTransient(ex, ct))
            {
                failures++;
                if (failures > _options.MaxRetries)
                    throw GiveUp(ex);
                await Task.Delay(RetryDelay(failures, ex), ct).ConfigureAwait(false);
            }
        }
    }

    private async Task FetchWholeAsync(SegmentState segment, CancellationToken ct)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_options.StallTimeout);

        using var request = HttpRequests.Create(_state.Url, _state.Headers);
        using var response = await _engine.Http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token)
            .ConfigureAwait(false);

        if (response.StatusCode != HttpStatusCode.OK)
            throw HttpRequests.ToException(response);

        long? length = response.Content.Headers.ContentLength;
        if (length is long known)
        {
            lock (_gate)
            {
                _state.TotalLength = known;
                segment.End = known - 1;
            }
        }

        var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        await using (body.ConfigureAwait(false))
            await CopyBodyAsync(body, segment, 0, readUntilEndOfStream: length is null, stall, ct).ConfigureAwait(false);

        if (length is null)
        {
            lock (_gate)
            {
                _state.TotalLength = segment.Downloaded;
                segment.End = segment.Downloaded - 1;
            }
        }
    }

    /// <summary>Streams a response body into the temp file at <paramref name="position"/>, updating the segment as it goes.</summary>
    private async Task CopyBodyAsync(
        Stream body,
        SegmentState segment,
        long position,
        bool readUntilEndOfStream,
        CancellationTokenSource stall,
        CancellationToken ct)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(_options.BufferSize);
        Interlocked.Increment(ref _activeConnections);
        try
        {
            while (true)
            {
                long allowed;
                lock (_gate)
                    allowed = segment.End - position + 1;
                if (allowed <= 0)
                    return; // Finished, or another connection took over the rest of this segment.

                stall.CancelAfter(_options.StallTimeout);
                int toRead = (int)Math.Min(ReadSize(), allowed);
                int read = await body.ReadAsync(buffer.AsMemory(0, toRead), stall.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (readUntilEndOfStream)
                        return;
                    throw new IOException("The server closed the connection before all data was received.");
                }

                // The segment may have been split while we were reading; never write past its new end.
                lock (_gate)
                    allowed = segment.End - position + 1;
                int toWrite = (int)Math.Clamp(allowed, 0, read);
                if (toWrite > 0)
                {
                    try
                    {
                        await RandomAccess.WriteAsync(_file!.SafeFileHandle, buffer.AsMemory(0, toWrite), position, ct)
                            .ConfigureAwait(false);
                    }
                    catch (IOException ex)
                    {
                        throw new DownloadException($"Could not write to the temporary file: {ex.Message}", ex);
                    }

                    position += toWrite;
                    lock (_gate)
                        segment.Downloaded += toWrite;
                    Interlocked.Add(ref _bytesThisRun, toWrite);
                }

                if (toWrite < read)
                    return;

                // Waiting for the speed limit isn't a stall, so the stall timer is off meanwhile
                // (it's restarted before the next read).
                if (IsSpeedLimited)
                {
                    stall.CancelAfter(Timeout.InfiniteTimeSpan);
                    await ThrottleAsync(read, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeConnections);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private bool IsSpeedLimited => _engine.SpeedLimiter.BytesPerSecond > 0 || _downloadLimiter?.BytesPerSecond > 0;

    private int ReadSize()
    {
        int size = _engine.SpeedLimiter.ReadSize(_options.BufferSize);
        return _downloadLimiter is null ? size : Math.Min(size, _downloadLimiter.ReadSize(_options.BufferSize));
    }

    private async Task ThrottleAsync(int bytes, CancellationToken ct)
    {
        if (_downloadLimiter is not null)
            await _downloadLimiter.WaitAsync(bytes, ct).ConfigureAwait(false);
        await _engine.SpeedLimiter.WaitAsync(bytes, ct).ConfigureAwait(false);
    }

    private async Task CompleteAsync()
    {
        long downloaded;
        long? total;
        lock (_gate)
        {
            downloaded = _state.DownloadedBytes;
            total = _state.TotalLength;
        }

        if (total is long expected && downloaded != expected)
            throw new DownloadException($"The download is incomplete ({downloaded:N0} of {expected:N0} bytes).");

        Directory.CreateDirectory(_state.DestinationDirectory);
        _state.FinalPath = MoveIntoPlace();
        _state.Status = DownloadStatus.Completed;
        await _engine.Store.DeleteAsync(_state.Id).ConfigureAwait(false);
        _progress?.Report(new DownloadProgress(_state.Id, downloaded, total ?? downloaded, 0, 0));
    }

    private string MoveIntoPlace()
    {
        if (_state.ReplaceExisting)
        {
            string path = Path.Combine(_state.DestinationDirectory, _state.FileName);
            try
            {
                if (!Directory.Exists(path))
                {
                    File.Move(_state.TempFilePath, path, overwrite: true);
                    return path;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // In use or read-only: keep it, and save the download under a new name instead.
            }
        }

        for (int attempt = 0; ; attempt++)
        {
            string target = FilePaths.GetAvailablePath(_state.DestinationDirectory, _state.FileName);
            try
            {
                File.Move(_state.TempFilePath, target, overwrite: false);
                return target;
            }
            catch (IOException) when (attempt < 5 && File.Exists(target))
            {
                // Another file took this name in the meantime; pick the next one.
            }
        }
    }

    // ---- Persistence and progress -----------------------------------------------------------

    /// <summary>
    /// Snapshot first, then flush the file, then save: the saved progress can therefore never
    /// claim bytes that aren't safely on disk.
    /// </summary>
    private async Task SaveCheckpointAsync(bool flush)
    {
        DownloadState snapshot;
        lock (_gate)
            snapshot = _state.Clone();

        if (flush)
            _file?.Flush(flushToDisk: true);

        await _saveLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _engine.Store.SaveAsync(snapshot).ConfigureAwait(false);
        }
        finally
        {
            _saveLock.Release();
        }
    }

    private async Task PeriodicSaveAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(_options.StateSaveInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    await SaveCheckpointAsync(flush: true).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Try again on the next tick; the download itself is unaffected.
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task ReportProgressLoopAsync(CancellationToken ct)
    {
        if (_progress is null)
            return;

        using var timer = new PeriodicTimer(_options.ProgressInterval);
        var clock = Stopwatch.StartNew();
        long lastBytes = 0;
        TimeSpan lastTime = TimeSpan.Zero;
        double speed = 0;
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                long bytes = Interlocked.Read(ref _bytesThisRun);
                TimeSpan now = clock.Elapsed;
                double instant = (bytes - lastBytes) / Math.Max(0.001, (now - lastTime).TotalSeconds);
                speed = speed == 0 ? instant : speed * 0.7 + instant * 0.3; // Smoothed.
                lastBytes = bytes;
                lastTime = now;

                long downloaded;
                long? total;
                lock (_gate)
                {
                    downloaded = _state.DownloadedBytes;
                    total = _state.TotalLength;
                }

                _progress.Report(new DownloadProgress(
                    _state.Id, downloaded, total, speed, Volatile.Read(ref _activeConnections)));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ---- Retry policy -----------------------------------------------------------------------

    private static bool IsTransient(Exception ex, CancellationToken ct) => ex switch
    {
        _ when ct.IsCancellationRequested => false,
        OperationCanceledException => true, // Stall timeout.
        DownloadException download => download.IsTransient,
        HttpRequestException or IOException => true,
        _ => false,
    };

    private TimeSpan RetryDelay(int failures, Exception ex)
    {
        if (ex is DownloadException { RetryAfter: TimeSpan retryAfter } && retryAfter > TimeSpan.Zero)
            return retryAfter < TimeSpan.FromMinutes(2) ? retryAfter : TimeSpan.FromMinutes(2);

        double exponential = _options.RetryBaseDelay.TotalMilliseconds * Math.Pow(2, failures - 1);
        double capped = Math.Min(exponential, _options.MaxRetryDelay.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(capped * (0.8 + Random.Shared.NextDouble() * 0.4));
    }

    private DownloadException GiveUp(Exception ex) =>
        new($"Giving up after {_options.MaxRetries} retries. Last error: {ex.Message}", ex);
}
