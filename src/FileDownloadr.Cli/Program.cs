using FileDownloadr.Cli;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Http;
using FileDownloadr.Core.Storage;

const string Usage = """
    FileDownloadr command-line test tool

    Usage:
      filedownloadr <url> [--output <folder>] [--connections <1-32>] [--name <file name>] [--limit <speed>]
      filedownloadr --list
      filedownloadr --cancel <url> [--output <folder>]
      filedownloadr <stream.m3u8|stream.mpd> [--max-height <pixels>] [--record-seconds <n>] [--keep-format] [--subtitles | --subtitles-srt] [--output <folder>] [--connections <1-32>] [--name <file name>] [--limit <speed>]

    Press Ctrl+C to pause. Run the same command again to resume.
    --cancel deletes an unfinished download's progress and partial file.
    --limit caps the speed, e.g. 500K or 2M (bytes per second).
    A .m3u8 (HLS) or .mpd (DASH) link is downloaded as a stream (best quality) and saved as one file; Ctrl+C
    stops a live recording, as does --record-seconds once it has recorded for that long.
    --keep-format saves a stream in its own format (its pieces joined as they are, e.g. .ts) instead of remuxing it.
    --subtitles saves a stream's subtitles beside it as they were sent (.vtt, .ttml); --subtitles-srt as SubRip (.srt).
    """;

if (!CliArgs.TryParse(args, out var options, out var error))
{
    if (error is not null)
        Console.Error.WriteLine(error + Environment.NewLine);
    Console.WriteLine(Usage);
    return error is null ? 0 : 1;
}

var store = AppFolders.OpenDatabase().States;
using var http = DownloadHttpClient.Create();
var engine = new DownloadEngine(http, store, AppFolders.Temp);
var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

if (options.List)
{
    var all = await store.LoadAllAsync();
    if (all.Count == 0)
        Console.WriteLine("No unfinished downloads.");
    foreach (var s in all)
    {
        string percent = s.TotalLength is > 0 ? $"{100.0 * s.DownloadedBytes / s.TotalLength.Value:0.0}%" : "?";
        Console.WriteLine($"{s.Status,-11} {percent,6}  {s.FileName}  ({s.Url})");
        Console.WriteLine($"            Saving to {s.DestinationDirectory}");
        if (s.Error is not null)
            Console.WriteLine($"            {s.Error}");
    }

    return 0;
}

if (options.Cancel)
    return await CancelAsync();

if (StreamCommand.IsStream(options.Url!))
    return await StreamCommand.RunAsync(engine, options, Path.GetFullPath(options.OutputDirectory ?? AppFolders.DefaultDownloads));

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Pause cleanly instead of killing the process.
    cts.Cancel();
};

string outputDirectory = Path.GetFullPath(options.OutputDirectory
    ?? AppFolders.DefaultDownloads);

DownloadState state;
try
{
    var existing = (await store.LoadAllAsync(cts.Token)).FirstOrDefault(s =>
        s.Url == options.Url && string.Equals(s.DestinationDirectory, outputDirectory, pathComparison));

    if (existing is not null)
    {
        state = existing;
        Console.WriteLine($"Resuming {state.FileName} ({ConsoleProgress.FormatBytes(state.DownloadedBytes)} already downloaded)");
    }
    else
    {
        Console.WriteLine("Checking file...");
        state = await engine.CreateAsync(
            new DownloadRequest
            {
                Url = options.Url!,
                DestinationDirectory = outputDirectory,
                FileName = options.FileName,
                MaxConnections = options.Connections,
            },
            cts.Token);
    }
}
catch (OperationCanceledException)
{
    Console.WriteLine("Cancelled.");
    return 130;
}
catch (DownloadException ex)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

Console.WriteLine($"File:        {state.FileName}");
Console.WriteLine($"Size:        {(state.TotalLength is long size ? ConsoleProgress.FormatBytes(size) : "unknown")}");
Console.WriteLine(state.SupportsRanges
    ? $"Resumable:   yes, up to {state.MaxConnections} connections"
    : "Resumable:   no (server doesn't support it), 1 connection");
Console.WriteLine($"Saving to:   {state.DestinationDirectory}");
if (options.SpeedLimit > 0)
    Console.WriteLine($"Speed limit: {ConsoleProgress.FormatBytes(options.SpeedLimit)}/s");
Console.WriteLine();

engine.SpeedLimiter.BytesPerSecond = options.SpeedLimit;
var result = await engine.RunAsync(state, new ConsoleProgress(), cancellationToken: cts.Token);
Console.WriteLine();

switch (result.Status)
{
    case DownloadStatus.Completed:
        Console.WriteLine($"Done: {result.FinalPath}");
        if (result.AverageBytesPerSecond is double average)
        {
            Console.WriteLine(
                $"Downloaded {ConsoleProgress.FormatBytes(result.BytesDownloaded)} in {ConsoleProgress.FormatDuration(result.Elapsed)}" +
                $" (average {ConsoleProgress.FormatBytes(average)}/s)");
        }

        return 0;
    case DownloadStatus.Paused:
        Console.WriteLine("Paused. Run the same command again to resume, or use --cancel to delete it.");
        return 130;
    default:
        Console.Error.WriteLine($"Failed: {result.Error}");
        Console.Error.WriteLine("Progress has been saved; run the same command again to retry.");
        return 1;
}

// Without --output, any unfinished download of the URL matches; with it, only the one saving to that folder.
async Task<int> CancelAsync()
{
    string? folder = options.OutputDirectory is null ? null : Path.GetFullPath(options.OutputDirectory);
    var matches = (await store.LoadAllAsync())
        .Where(s => s.Url == options.Url && (folder is null || string.Equals(s.DestinationDirectory, folder, pathComparison)))
        .ToList();

    if (matches.Count == 0)
    {
        Console.Error.WriteLine("There's no unfinished download of that URL" + (folder is null ? "." : $" saving to {folder}."));
        return 1;
    }

    if (matches.Count > 1)
    {
        Console.Error.WriteLine("That URL is being downloaded to more than one folder. Add --output to pick one:");
        foreach (var s in matches)
            Console.Error.WriteLine($"  {s.DestinationDirectory}");
        return 1;
    }

    var download = matches[0];
    try
    {
        await engine.RemoveAsync(download);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"Couldn't delete the partial file: {ex.Message}");
        Console.Error.WriteLine("If it's still downloading in another window, press Ctrl+C there first, then try again.");
        return 1;
    }

    Console.WriteLine($"Cancelled {download.FileName}: deleted its progress and partial file.");
    return 0;
}
