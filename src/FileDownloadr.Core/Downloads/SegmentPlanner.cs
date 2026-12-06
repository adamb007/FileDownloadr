namespace FileDownloadr.Core.Downloads;

internal static class SegmentPlanner
{
    /// <summary>Splits a file into up to <paramref name="maxConnections"/> contiguous segments of at least <paramref name="minSegmentSize"/> bytes.</summary>
    public static List<SegmentState> Plan(long totalLength, int maxConnections, long minSegmentSize)
    {
        if (totalLength <= 0)
            return [];

        int count = (int)Math.Clamp(totalLength / minSegmentSize, 1, Math.Max(1, maxConnections));
        long size = totalLength / count;
        var segments = new List<SegmentState>(count);
        long start = 0;
        for (int i = 0; i < count; i++)
        {
            long end = i == count - 1 ? totalLength - 1 : start + size - 1;
            segments.Add(new SegmentState { Start = start, End = end });
            start = end + 1;
        }

        return segments;
    }

    /// <summary>
    /// Gives the upper half of a segment's remaining bytes to a new segment, shrinking the original.
    /// Returns null when the remainder is too small to be worth splitting.
    /// </summary>
    public static SegmentState? TrySplit(SegmentState segment, long minSegmentSize)
    {
        long remaining = segment.Remaining;
        if (remaining < 2 * minSegmentSize)
            return null;

        long mid = segment.NextOffset + remaining / 2;
        var tail = new SegmentState { Start = mid, End = segment.End };
        segment.End = mid - 1;
        return tail;
    }
}
