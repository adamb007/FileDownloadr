using FileDownloadr.Cli;
using FileDownloadr.Core.Downloads;
using FileDownloadr.Core.Http;
using FileDownloadr.Core.Storage;

const string Usage = """
    FileDownloadr command-line test tool

    Usage:
      filedownloadr <url> [--output <folder>] [--connections <1-32>] [--name <file name>]
      filedownloadr --list

    Press Ctrl+C to pause. Run the same command again to resume.
    """;

if (!CliArgs.TryParse(args, out var options, out var error))
{
    if (error is not null)
        Console.Error.WriteLine(error + Environment.NewLine);
    Console.WriteLine(Usage);
    return error is null ? 0 : 1;
}

string appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FileDownloadr");
var store = new JsonFileStateStore(Path.Combine(appData, "State"));

if (options.List)
{
    var all = await store.LoadAllAsync();
    if (all.Count == 0)
        Console.WriteLine("No unfinished downloads.");
    foreach (var s in all)
    {
        string percent = s.TotalLength is > 0 ? $"{100.0 * s.DownloadedBytes / s.TotalLength.Value:0.0}%" : "?";
        Console.WriteLine($"{s.Status,-11} {percent,6}  {s.FileName}  ({s.Url})");
        if (s.Error is not null)
            Console.WriteLine($"            {s.Error}");
    }

    return 0;
}

using var http = DownloadHttpClient.Create();
var engine = new DownloadEngine(http, store, Path.Combine(appData, "Temp"));

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true; // Pause cleanly instead of killing the process.
    cts.Cancel();
};

string outputDirectory = Path.GetFullPath(options.OutputDirectory
    ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"));
var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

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
Console.WriteLine();

var result = await engine.RunAsync(state, new ConsoleProgress(), cts.Token);
Console.WriteLine();

switch (result.Status)
{
    case DownloadStatus.Completed:
        Console.WriteLine($"Done: {result.FinalPath}");
        return 0;
    case DownloadStatus.Paused:
        Console.WriteLine("Paused. Run the same command again to resume.");
        return 130;
    default:
        Console.Error.WriteLine($"Failed: {result.Error}");
        Console.Error.WriteLine("Progress has been saved; run the same command again to retry.");
        return 1;
}
