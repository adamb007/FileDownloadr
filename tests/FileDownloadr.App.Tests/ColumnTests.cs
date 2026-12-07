using System.ComponentModel;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Tests;

public class ColumnTests
{
    [Fact]
    public void ClickingAHeader_SortsUpThenDownThenBackToQueueOrder()
    {
        var columns = DownloadColumns.ForCurrent();
        var size = columns["size"];
        Assert.Null(columns.SortColumn);
        Assert.Null(columns.SortSetting); // The usual order isn't written down.

        size.SortCommand.Execute(null);
        Assert.Equal((size, ListSortDirection.Ascending), (columns.SortColumn, columns.SortDirection));
        Assert.Equal("▲", size.SortArrow);
        Assert.Equal("size ascending", columns.SortSetting);

        size.SortCommand.Execute(null);
        Assert.Equal(ListSortDirection.Descending, columns.SortDirection);
        Assert.Equal("▼", size.SortArrow);

        size.SortCommand.Execute(null);
        Assert.Null(columns.SortColumn);
        Assert.Equal("", size.SortArrow);

        // Another column starts again from ascending, and only it shows an arrow.
        size.SortCommand.Execute(null);
        columns["status"].SortCommand.Execute(null);
        Assert.Equal((columns["status"], ListSortDirection.Ascending), (columns.SortColumn, columns.SortDirection));
        Assert.Equal("", size.SortArrow);
    }

    [Fact]
    public void FinishedDownloads_AreMostRecentFirst_UntilSortedOtherwise()
    {
        var columns = DownloadColumns.ForCompleted();
        var finished = columns["finished"];
        Assert.Equal((finished, ListSortDirection.Descending), (columns.SortColumn, columns.SortDirection));
        Assert.Null(columns.SortSetting);

        // Already newest first, so the first click shows oldest first, and the next goes back.
        finished.SortCommand.Execute(null);
        Assert.Equal(ListSortDirection.Ascending, columns.SortDirection);
        finished.SortCommand.Execute(null);
        Assert.Equal(ListSortDirection.Descending, columns.SortDirection);
        Assert.Null(columns.SortSetting);

        columns["name"].SortCommand.Execute(null);
        columns["name"].SortCommand.Execute(null);
        columns["name"].SortCommand.Execute(null);
        Assert.Equal((finished, ListSortDirection.Descending), (columns.SortColumn, columns.SortDirection));
    }

    [Fact]
    public void DraggingABoundary_TradesWidthBetweenTheTwoColumnsBesideIt()
    {
        var columns = DownloadColumns.ForCurrent();
        var (progress, speed, timeLeft) = (columns["progress"], columns["speed"], columns["timeLeft"]);

        Assert.Equal(30, columns.DragBoundary(3, 30)); // Between progress and speed.
        Assert.Equal((200, 90, 90), (progress.Width, speed.Width, timeLeft.Width));

        // Neither may get narrower than its minimum, so the boundary stops there.
        Assert.Equal(0, columns.DragBoundary(3, 50));
        Assert.Equal(-110, columns.DragBoundary(3, -500));
        Assert.Equal((90, 200), (progress.Width, speed.Width));
    }

    [Fact]
    public void DraggingTheNameBoundary_ResizesTheColumnBesideIt_AndTheNameTakesTheRest()
    {
        var columns = DownloadColumns.ForCurrent();
        var size = columns["size"];

        Assert.Equal(-50, columns.DragBoundary(1, -50));
        Assert.Equal(220, size.Width);
        Assert.Equal(200, columns["name"].Width); // Its least width; it fills whatever is left.

        columns.DragBoundary(1, -10_000);
        Assert.Equal(DownloadColumn.MaxWidth, size.Width);
        Assert.Equal(0, columns.DragBoundary(0, 10));
        Assert.Equal(0, columns.DragBoundary(6, 10));
    }

    [Fact]
    public void WidthsAndSort_AreRestored_IgnoringAnythingOdd()
    {
        var columns = DownloadColumns.ForCurrent();
        columns.DragBoundary(2, 40);
        columns["speed"].SortCommand.Execute(null);
        columns["speed"].SortCommand.Execute(null);

        var restored = DownloadColumns.ForCurrent();
        restored.Restore(columns.SortSetting, columns.WidthSetting);
        Assert.Equal(columns.Columns.Select(c => c.Width), restored.Columns.Select(c => c.Width));
        Assert.Equal((restored["speed"], ListSortDirection.Descending), (restored.SortColumn, restored.SortDirection));
        Assert.Equal("size=210;progress=130;speed=120;timeLeft=90;status=100", columns.WidthSetting);

        var odd = DownloadColumns.ForCurrent();
        odd.Restore("bogus upwards", "size=abc;progress=5;speed=99999;name=900;nonsense;=;status=NaN");
        Assert.Null(odd.SortColumn);
        Assert.Equal([200, 170, 90, DownloadColumn.MaxWidth, 90, 100], odd.Columns.Select(c => c.Width));
    }
}
