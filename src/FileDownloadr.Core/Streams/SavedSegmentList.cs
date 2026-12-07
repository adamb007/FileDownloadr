using System.Globalization;
using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Streams;

/// <summary>
/// A track folder's list of the pieces saved for joining (<c>segments.txt</c>): one line per piece, "number duration-ticks
/// discontinuity(0/1) init-file-or-dash". It is appended to as pieces are saved, so a resumed live recording keeps what
/// the playlist or manifest no longer lists.
/// </summary>
internal static class SavedSegmentList
{
    private const string FileName = "segments.txt";

    /// <summary>The pieces an earlier run listed, up to the first whose file is missing or whose line is damaged.</summary>
    public static async Task<List<SavedSegment>> ReadAsync(string folder, CancellationToken ct)
    {
        var saved = new List<SavedSegment>();
        string path = Path.Combine(folder, FileName);
        if (!File.Exists(path))
            return saved;

        var invariant = CultureInfo.InvariantCulture;
        foreach (string line in await File.ReadAllLinesAsync(path, ct).ConfigureAwait(false))
        {
            string[] parts = line.Split(' ');
            if (parts.Length != 4
                || !long.TryParse(parts[0], invariant, out long number)
                || !long.TryParse(parts[1], invariant, out long ticks)
                || parts[2] is not ("0" or "1")
                || (saved.Count > 0 && number <= saved[^1].SequenceNumber))
            {
                break;
            }

            string segmentPath = StreamFetcher.SegmentPath(folder, number);
            string? initPath = parts[3] == "-" ? null : Path.Combine(folder, Path.GetFileName(parts[3]));
            if (!File.Exists(segmentPath) || (initPath is not null && !File.Exists(initPath)))
                break;
            saved.Add(new SavedSegment(number, segmentPath, initPath, TimeSpan.FromTicks(ticks), parts[2] == "1"));
        }

        return saved;
    }

    public static async Task AppendAsync(string folder, IEnumerable<SavedSegment> segments, CancellationToken ct)
    {
        var invariant = CultureInfo.InvariantCulture;
        var lines = segments.Select(s => string.Create(invariant,
            $"{s.SequenceNumber} {s.Duration.Ticks} {(s.Discontinuity ? 1 : 0)} {(s.InitPath is null ? "-" : Path.GetFileName(s.InitPath))}")).ToList();
        if (lines.Count == 0)
            return;
        try
        {
            await File.AppendAllLinesAsync(Path.Combine(folder, FileName), lines, ct).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new DownloadException($"Could not save a segment: {ex.Message}", ex);
        }
    }
}
