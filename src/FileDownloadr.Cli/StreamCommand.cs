using System.Security.Cryptography;
using System.Text;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Dash;
using FileDownloadr.Core.Streams.Hls;
using FileDownloadr.Core.Streams.Subtitles;

namespace FileDownloadr.Cli;

/// <summary>Downloads an HLS stream (a .m3u8 link) or a DASH stream (a .mpd link) and saves it as one file.</summary>
internal static class StreamCommand
{
    public static bool IsStream(Uri url) => HlsLinks.IsPlaylistLink(url) || DashLinks.IsManifestLink(url);

    public static async Task<int> RunAsync(DownloadEngine engine, CliArgs options, string outputDirectory)
    {
        var url = options.Url!;
        using var pause = new CancellationTokenSource();
        using var stop = new CancellationTokenSource();
        bool live = false;
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            if (live && !stop.IsCancellationRequested)
            {
                Console.WriteLine();
                Console.WriteLine("Stopping the recording...");
                stop.Cancel();
            }
            else
            {
                pause.Cancel();
            }
        };

        // The same link to the same folder always uses the same work folder, so running again resumes.
        string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{url.AbsoluteUri}|{outputDirectory}")))[..16];
        string work = Path.Combine(AppFolders.Temp, "streams", id.ToLowerInvariant());
        engine.SpeedLimiter.BytesPerSecond = options.SpeedLimit;
        bool dash = DashLinks.IsManifestLink(url);

        try
        {
            Console.WriteLine(dash ? "Reading the manifest..." : "Reading the playlist...");
            var download = dash
                ? await PlanDashAsync(engine, options, work, stop.Token, pause.Token)
                : await PlanHlsAsync(engine, options, work, stop.Token, pause.Token);
            Console.WriteLine($"Saving to:   {outputDirectory}");
            Console.WriteLine();

            var started = DateTime.UtcNow;
            var progress = new SyncProgress<StreamFetchProgress>(p =>
            {
                if (p.IsLive && !live)
                {
                    live = true;
                    if (options.RecordSeconds is { } seconds)
                        stop.CancelAfter(TimeSpan.FromSeconds(seconds));
                }

                string share = p.Fraction is double fraction ? $"{fraction * 100,5:0.0}%" : "  live";
                Console.Write($"\r{share}  {p.SegmentsDone}/{p.SegmentsKnown} segments  {ConsoleProgress.FormatBytes(p.BytesDownloaded)}   " +
                    (live ? "(Ctrl+C to stop recording)" : ""));
            });
            var saved = await download(progress);
            Console.WriteLine();

            Console.WriteLine("Joining the segments...");
            string partial = Path.Combine(work, "output.part");
            string extension;
            List<JoinedFile> audioFiles = [];
            if (options.KeepFormat)
            {
                var files = await StreamJoiner.JoinAsync(saved, partial, cancellationToken: pause.Token);
                extension = files[0].Extension;
                audioFiles.AddRange(files.Skip(1));
            }
            else
            {
                var container = await StreamRemuxer.RemuxAsync(saved, partial, cancellationToken: pause.Token);
                extension = container.FileExtension();
            }

            var subtitles = await SubtitleWriter.WriteAllAsync(saved, options.Subtitles, dash, work, pause.Token);
            string name = FileNameResolver.ForStream(url, options.FileName, extension);
            Directory.CreateDirectory(outputDirectory);
            string path = FilePaths.GetAvailablePath(outputDirectory, name);
            File.Move(partial, path);
            var elapsed = DateTime.UtcNow - started;
            Console.WriteLine($"Done: {path}");
            foreach (var audio in audioFiles)
            {
                string audioPath = FilePaths.GetAvailablePath(outputDirectory, StreamJoiner.AudioFileName(path, audio.Extension));
                File.Move(audio.Path, audioPath);
                Console.WriteLine($"Audio: {audioPath}");
            }

            foreach (var subtitle in subtitles)
            {
                string subtitlePath = FilePaths.GetAvailablePath(outputDirectory, Path.GetFileNameWithoutExtension(path) + subtitle.Suffix);
                File.Move(subtitle.Path, subtitlePath);
                Console.WriteLine($"Subtitles: {subtitlePath}");
            }

            Directory.Delete(work, recursive: true);
            Console.WriteLine($"Downloaded {ConsoleProgress.FormatBytes(saved.BytesDownloaded)} in {ConsoleProgress.FormatDuration(elapsed)}" +
                $", {saved.Tracks.Count} track(s), {ConsoleProgress.FormatDuration(saved.Tracks[0].Duration)} long");
            return 0;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine();
            Console.WriteLine("Paused. Run the same command again to carry on.");
            return 130;
        }
        catch (ContentProtectedException ex)
        {
            Console.WriteLine();
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine($"({ex.Check.Reason})");
            return 1;
        }
        catch (DownloadException ex)
        {
            Console.WriteLine();
            Console.Error.WriteLine($"Error: {ex.Message}");
            return 1;
        }
    }

    private static async Task<Func<IProgress<StreamFetchProgress>, Task<SavedStream>>> PlanHlsAsync(
        DownloadEngine engine, CliArgs options, string work, CancellationToken stop, CancellationToken pause)
    {
        var downloader = new HlsDownloader(engine, connections: options.Connections);
        var plan = await downloader.PlanAsync(options.Url!, maxHeight: options.MaxHeight, cancellationToken: pause);
        plan = plan with { Subtitles = WantedSubtitles(options, plan.Subtitles) };
        if (plan.Variant is { } variant)
            WriteQuality(variant.Resolution, variant.Bandwidth, variant.Codecs);

        if (!options.KeepFormat)
            StreamRemuxer.EnsureCanSave(plan);
        Console.WriteLine($"Audio:       {(plan.AudioPlaylist is null ? "in the video stream" : "separate track")}");
        return progress => downloader.DownloadAsync(plan, work, progress, stop, pause);
    }

    private static async Task<Func<IProgress<StreamFetchProgress>, Task<SavedStream>>> PlanDashAsync(
        DownloadEngine engine, CliArgs options, string work, CancellationToken stop, CancellationToken pause)
    {
        var downloader = new DashDownloader(engine, connections: options.Connections);
        var plan = await downloader.PlanAsync(options.Url!, maxHeight: options.MaxHeight, cancellationToken: pause);
        plan = plan with { Subtitles = WantedSubtitles(options, plan.Subtitles) };
        if (plan.Quality is { } quality)
            WriteQuality(quality.HasVideo ? quality.Resolution ?? "video" : null, quality.Bandwidth, quality.Codecs);

        if (!options.KeepFormat)
            StreamRemuxer.EnsureCanSave(plan.Container, plan.Codecs);
        string audio = plan.Audio is { } track ? $"separate track ({track.Language ?? "language not given"})"
            : plan.Main.ContentType == DashContentType.Audio ? "audio only"
            : "none separate";
        Console.WriteLine($"Audio:       {audio}");
        if (plan.IsLive)
            Console.WriteLine("Live:        recording" + (options.RecordSeconds is { } seconds ? $" for {seconds} s" : " until it ends, or Ctrl+C"));
        return progress => downloader.DownloadAsync(plan, work, progress, stop, pause);
    }

    /// <summary>The subtitle tracks to save: none unless asked for.</summary>
    private static IReadOnlyList<StreamSubtitleTrack> WantedSubtitles(CliArgs options, IReadOnlyList<StreamSubtitleTrack> offered)
    {
        if (options.Subtitles == SubtitleOutput.None)
            return [];
        Console.WriteLine($"Subtitles:   {(offered.Count == 0 ? "none" : string.Join(", ", offered.Select(s => s.Language ?? s.Name ?? "?")))}");
        return offered;
    }

    private static void WriteQuality(string? resolution, long bandwidth, IReadOnlyList<string> codecs) =>
        Console.WriteLine($"Quality:     {resolution ?? "audio only"}, {ConsoleProgress.FormatBytes(bandwidth / 8)}/s" +
            (codecs.Count > 0 ? $" ({string.Join(", ", codecs)})" : ""));

    /// <summary>Reports straight away on the calling thread (Progress&lt;T&gt; would post them out of order).</summary>
    private sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
    {
        private readonly Lock _lock = new();

        public void Report(T value)
        {
            lock (_lock)
                report(value);
        }
    }
}
