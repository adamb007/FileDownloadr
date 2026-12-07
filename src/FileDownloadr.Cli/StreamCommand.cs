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
    private static readonly string[] GenericNames = ["index", "master", "playlist", "prog_index", "main", "manifest", "stream"];

    public static bool IsStream(Uri url) => url.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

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

            StreamRemuxer.EnsureCanSave(plan);
            Console.WriteLine($"Audio:       {(plan.AudioPlaylist is null ? "in the video stream" : "separate track")}");
            Console.WriteLine($"Saving to:   {outputDirectory}");
            Console.WriteLine();

            var started = DateTime.UtcNow;
            var progress = new SyncProgress<HlsProgress>(p =>
            {
                live = p.IsLive;
                string share = p.Fraction is double fraction ? $"{fraction * 100,5:0.0}%" : "  live";
                Console.Write($"\r{share}  {p.SegmentsDone}/{p.SegmentsKnown} segments  {ConsoleProgress.FormatBytes(p.BytesDownloaded)}   " +
                    (live ? "(Ctrl+C to stop recording)" : ""));
            });
            var download = await downloader.DownloadAsync(plan, work, progress, stop.Token, pause.Token);
            Console.WriteLine();

            Console.WriteLine("Joining the segments...");
            string name = FileNameResolver.Sanitize(options.FileName ?? NameFor(url));
            string partial = Path.Combine(work, "output.part");
            var container = await StreamRemuxer.RemuxAsync(download, partial, cancellationToken: pause.Token);
            string extension = container switch { StreamContainer.WebM => ".webm", StreamContainer.Mkv => ".mkv", _ => ".mp4" };
            if (!name.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                name += extension;

            Directory.CreateDirectory(outputDirectory);
            string path = FilePaths.GetAvailablePath(outputDirectory, name);
            File.Move(partial, path);
            Directory.Delete(work, recursive: true);

            var elapsed = DateTime.UtcNow - started;
            Console.WriteLine($"Done: {path}");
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

    /// <summary>A file name from the link: its last part, or the folder above when that is a generic name.</summary>
    private static string NameFor(Uri url)
    {
        var parts = url.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.UnescapeDataString).ToList();
        for (int i = parts.Count - 1; i >= 0; i--)
        {
            string part = Path.GetFileNameWithoutExtension(parts[i]);
            if (part.Length > 0 && !GenericNames.Contains(part, StringComparer.OrdinalIgnoreCase))
                return part;
        }

        return "stream";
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
