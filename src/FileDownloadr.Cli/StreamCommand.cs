using System.Security.Cryptography;
using System.Text;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Files;
using FileDownloadr.Core.Storage;
using FileDownloadr.Core.Streams;
using FileDownloadr.Core.Streams.Hls;

namespace FileDownloadr.Cli;

/// <summary>Downloads an HLS stream (a .m3u8 link) and saves it as one file.</summary>
internal static class StreamCommand
{
    public static bool IsStream(Uri url) => HlsLinks.IsPlaylistLink(url);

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
        var downloader = new HlsDownloader(engine, connections: options.Connections);
        engine.SpeedLimiter.BytesPerSecond = options.SpeedLimit;

        try
        {
            Console.WriteLine("Reading the playlist...");
            var plan = await downloader.PlanAsync(url, maxHeight: options.MaxHeight, cancellationToken: pause.Token);
            if (plan.Variant is { } variant)
            {
                Console.WriteLine($"Quality:     {variant.Resolution ?? "audio only"}, {ConsoleProgress.FormatBytes(variant.Bandwidth / 8)}/s" +
                    (variant.Codecs.Count > 0 ? $" ({string.Join(", ", variant.Codecs)})" : ""));
            }

            if (!options.KeepFormat)
                StreamRemuxer.EnsureCanSave(plan);
            Console.WriteLine($"Audio:       {(plan.AudioPlaylist is null ? "in the video stream" : "separate track")}");
            Console.WriteLine($"Saving to:   {outputDirectory}");
            Console.WriteLine();

            var started = DateTime.UtcNow;
            var progress = new SyncProgress<StreamFetchProgress>(p =>
            {
                live = p.IsLive;
                string share = p.Fraction is double fraction ? $"{fraction * 100,5:0.0}%" : "  live";
                Console.Write($"\r{share}  {p.SegmentsDone}/{p.SegmentsKnown} segments  {ConsoleProgress.FormatBytes(p.BytesDownloaded)}   " +
                    (live ? "(Ctrl+C to stop recording)" : ""));
            });
            var download = await downloader.DownloadAsync(plan, work, progress, stop.Token, pause.Token);
            Console.WriteLine();

            Console.WriteLine("Joining the segments...");
            string partial = Path.Combine(work, "output.part");
            string extension;
            List<JoinedFile> audioFiles = [];
            if (options.KeepFormat)
            {
                var files = await StreamJoiner.JoinAsync(download, partial, cancellationToken: pause.Token);
                extension = files[0].Extension;
                audioFiles.AddRange(files.Skip(1));
            }
            else
            {
                var container = await StreamRemuxer.RemuxAsync(download, partial, cancellationToken: pause.Token);
                extension = container switch { StreamContainer.WebM => ".webm", StreamContainer.Mkv => ".mkv", _ => ".mp4" };
            }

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

            Directory.Delete(work, recursive: true);
            Console.WriteLine($"Downloaded {ConsoleProgress.FormatBytes(download.BytesDownloaded)} in {ConsoleProgress.FormatDuration(elapsed)}" +
                $", {download.Tracks.Count} track(s), {ConsoleProgress.FormatDuration(download.Tracks[0].Duration)} long");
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
