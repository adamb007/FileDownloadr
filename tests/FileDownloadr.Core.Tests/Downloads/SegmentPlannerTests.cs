using FileDownloadr.Core.Downloads;

namespace FileDownloadr.Core.Tests.Downloads;

public class SegmentPlannerTests
{
    [Theory]
    [InlineData(1, 8, 1024, 1)]
    [InlineData(1000, 8, 1024, 1)]           // Smaller than one minimum segment.
    [InlineData(8 * 1024, 8, 1024, 8)]
    [InlineData(5 * 1024 + 7, 8, 1024, 5)]   // Limited by the minimum segment size.
    [InlineData(10_000_000, 8, 1024, 8)]     // Limited by the connection count.
    [InlineData(10_000_000, 1, 1024, 1)]
    [InlineData(10_000_000, 0, 1024, 1)]     // Never fewer than one segment.
    public void Plan_CoversTheWholeFileWithContiguousSegments(long total, int maxConnections, long minSize, int expectedCount)
    {
        var segments = SegmentPlanner.Plan(total, maxConnections, minSize);

        Assert.Equal(expectedCount, segments.Count);
        Assert.Equal(0, segments[0].Start);
        Assert.Equal(total - 1, segments[^1].End);
        for (int i = 1; i < segments.Count; i++)
            Assert.Equal(segments[i - 1].End + 1, segments[i].Start);
        Assert.All(segments, s => Assert.Equal(0, s.Downloaded));
        Assert.Equal(total, segments.Sum(s => s.Length));
        if (segments.Count > 1)
            Assert.All(segments, s => Assert.True(s.Length >= minSize));
    }

    [Fact]
    public void Plan_EmptyFile_HasNoSegments()
    {
        Assert.Empty(SegmentPlanner.Plan(0, 8, 1024));
    }

    [Fact]
    public void TrySplit_GivesTheUpperHalfOfTheRemainingBytesToANewSegment()
    {
        var segment = new SegmentState { Start = 0, End = 999, Downloaded = 200 };

        var tail = SegmentPlanner.TrySplit(segment, minSegmentSize: 100);

        Assert.NotNull(tail);
        Assert.Equal(599, segment.End);
        Assert.Equal(400, segment.Remaining);
        Assert.Equal(600, tail.Start);
        Assert.Equal(999, tail.End);
        Assert.Equal(0, tail.Downloaded);
        Assert.Equal(400, tail.Remaining);
    }

    [Fact]
    public void TrySplit_SplitsWhenExactlyTwiceTheMinimumRemains()
    {
        var segment = new SegmentState { Start = 1000, End = 1199 };

        var tail = SegmentPlanner.TrySplit(segment, minSegmentSize: 100);

        Assert.NotNull(tail);
        Assert.Equal(1099, segment.End);
        Assert.Equal(1100, tail.Start);
        Assert.Equal(1199, tail.End);
    }

    [Fact]
    public void TrySplit_LeavesSmallSegmentsAlone()
    {
        var segment = new SegmentState { Start = 0, End = 999, Downloaded = 801 }; // 199 bytes left.

        Assert.Null(SegmentPlanner.TrySplit(segment, minSegmentSize: 100));
        Assert.Equal(999, segment.End);
    }

    [Fact]
    public void TrySplit_NeverSplitsBehindTheBytesAlreadyDownloaded()
    {
        var segment = new SegmentState { Start = 500, End = 10_499, Downloaded = 7_000 };

        var tail = SegmentPlanner.TrySplit(segment, minSegmentSize: 1000);

        Assert.NotNull(tail);
        Assert.True(tail.Start > segment.NextOffset);
        Assert.Equal(segment.End + 1, tail.Start);
        Assert.Equal(10_499, tail.End);
    }
}
