using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace FileDownloadr.App.ViewModels;

/// <summary>A column of the download list: its width, and how its header sorts the list.</summary>
public sealed partial class DownloadColumn : ObservableObject
{
    public const double MaxWidth = 600;

    public DownloadColumn(string key, string header, double width, double minWidth, Comparison<DownloadViewModel>? compare,
        bool fills = false, bool changesOften = false, double indent = 0)
    {
        Key = key;
        Header = header;
        Width = width;
        MinWidth = minWidth;
        Compare = compare;
        Fills = fills;
        ChangesOften = changesOften;
        Indent = indent;
    }

    /// <summary>Names the column in the settings file.</summary>
    public string Key { get; }

    public string Header { get; }

    public double MinWidth { get; }

    /// <summary>Takes up whatever width the other columns leave (the name).</summary>
    public bool Fills { get; }

    /// <summary>
    /// Its values change with every progress report (speed, time left), so the list is only re-sorted by it when
    /// downloads are added, start, stop or finish, rather than rows jumping about every second.
    /// </summary>
    public bool ChangesOften { get; }

    /// <summary>Space before the header text, matching the rows.</summary>
    public double Indent { get; }

    internal Comparison<DownloadViewModel>? Compare { get; }

    public bool CanSort => Compare is not null;

    /// <summary>The column's width in pixels; for the column that fills, the least it may have.</summary>
    [ObservableProperty]
    public partial double Width { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortArrow))]
    public partial ListSortDirection? SortDirection { get; internal set; }

    /// <summary>Shown beside the header of the column the list is sorted by.</summary>
    public string SortArrow => SortDirection switch
    {
        ListSortDirection.Ascending => "▲",
        ListSortDirection.Descending => "▼",
        _ => "",
    };

    /// <summary>Set by <see cref="DownloadColumns"/>: sorts the list by this column.</summary>
    public IRelayCommand SortCommand { get; internal set; } = new RelayCommand(() => { });
}

/// <summary>
/// The columns of one tab's list, shared by its header and every row so they line up: their widths (changed by
/// dragging the boundaries in the header) and which one the list is sorted by.
/// </summary>
public sealed class DownloadColumns
{
    private readonly DownloadColumn? _defaultColumn;
    private readonly ListSortDirection _defaultDirection;
    private readonly Comparison<DownloadViewModel> _naturalOrder;

    /// <param name="naturalOrder">The order when not sorted by a column; also breaks ties.</param>
    /// <param name="defaultColumn">Sorted by this column unless the user picks another (null for the natural order).</param>
    public DownloadColumns(IReadOnlyList<DownloadColumn> columns, Comparison<DownloadViewModel> naturalOrder,
        DownloadColumn? defaultColumn = null, ListSortDirection defaultDirection = ListSortDirection.Ascending)
    {
        Columns = columns;
        _naturalOrder = naturalOrder;
        _defaultColumn = defaultColumn;
        _defaultDirection = defaultDirection;
        foreach (var column in columns)
            column.SortCommand = new RelayCommand(() => SortBy(column), () => column.CanSort);
        SetSort(defaultColumn, defaultDirection);
    }

    public IReadOnlyList<DownloadColumn> Columns { get; }

    public DownloadColumn? SortColumn { get; private set; }

    public ListSortDirection SortDirection { get; private set; }

    /// <summary>The user sorted the list differently.</summary>
    public event EventHandler? SortChanged;

    public DownloadColumn this[string key] => Columns.Single(c => c.Key == key);

    /// <summary>Compares two rows as the list is sorted now.</summary>
    public int Compare(DownloadViewModel a, DownloadViewModel b)
    {
        int result = SortColumn?.Compare is { } compare ? compare(a, b) : 0;
        if (SortDirection == ListSortDirection.Descending)
            result = -result;
        return result != 0 ? result : _naturalOrder(a, b);
    }

    /// <summary>
    /// A click on a column's header: ascending, then descending, then back to the list's usual order, skipping any
    /// step that wouldn't change anything.
    /// </summary>
    public void SortBy(DownloadColumn column)
    {
        if (!column.CanSort)
            return;

        (DownloadColumn? Column, ListSortDirection Direction)[] cycle =
        [
            (column, ListSortDirection.Ascending),
            (column, ListSortDirection.Descending),
            (_defaultColumn, _defaultDirection),
        ];
        var current = (SortColumn, SortDirection);
        int at = Array.IndexOf(cycle, current);
        for (int step = 1; step <= cycle.Length; step++)
        {
            var next = cycle[(at + step) % cycle.Length];
            if (next != current)
            {
                SetSort(next.Column, next.Direction);
                SortChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }
    }

    /// <summary>
    /// Moves the boundary on the left of column <paramref name="index"/> by <paramref name="delta"/> pixels. The
    /// columns either side give and take the space (the name column takes up whatever is left), and the others stay put.
    /// Returns how far it actually moved, which is less when a column reaches its smallest or largest width.
    /// </summary>
    public double DragBoundary(int index, double delta)
    {
        if (index < 1 || index >= Columns.Count)
            return 0;

        var left = Columns[index - 1];
        var right = Columns[index];
        double d = delta;
        d = Math.Min(d, right.Width - right.MinWidth); // Right can't get too narrow...
        d = Math.Max(d, right.Width - DownloadColumn.MaxWidth); // ...or too wide.
        if (!left.Fills)
        {
            d = Math.Max(d, left.MinWidth - left.Width);
            d = Math.Min(d, DownloadColumn.MaxWidth - left.Width);
        }

        right.Width -= d;
        if (!left.Fills)
            left.Width += d;
        return d;
    }

    /// <summary>For the settings file: the sort, such as "size descending", or null for the usual order.</summary>
    public string? SortSetting => SortColumn == _defaultColumn && SortDirection == _defaultDirection
        ? null
        : SortColumn is null ? "none" : $"{SortColumn.Key} {SortDirection.ToString().ToLowerInvariant()}";

    /// <summary>For the settings file: the width of every column that has one, such as "size=170;speed=120".</summary>
    public string WidthSetting => string.Join(';', Columns.Where(c => !c.Fills)
        .Select(c => FormattableString.Invariant($"{c.Key}={Math.Round(c.Width)}")));

    /// <summary>Restores what <see cref="SortSetting"/> and <see cref="WidthSetting"/> saved, ignoring anything odd.</summary>
    public void Restore(string? sort, string? widths)
    {
        foreach (string part in (widths ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part.Split('=') is [string key, string value]
                && Columns.FirstOrDefault(c => c.Key == key && !c.Fills) is { } column
                && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double width)
                && double.IsFinite(width))
            {
                column.Width = Math.Clamp(width, column.MinWidth, DownloadColumn.MaxWidth);
            }
        }

        if (sort == "none")
        {
            SetSort(null, ListSortDirection.Ascending);
        }
        else if (sort?.Split(' ') is [string key, string direction]
            && Columns.FirstOrDefault(c => c.Key == key && c.CanSort) is { } column
            && Enum.TryParse<ListSortDirection>(direction, ignoreCase: true, out var parsed))
        {
            SetSort(column, parsed);
        }
    }

    private void SetSort(DownloadColumn? column, ListSortDirection direction)
    {
        SortColumn = column;
        SortDirection = direction;
        foreach (var each in Columns)
            each.SortDirection = each == column ? direction : null;
    }

    // ---- The two tabs' columns -------------------------------------------------------------

    public static DownloadColumns ForCurrent()
    {
        DownloadColumn[] columns =
        [
            new("name", "Name", 200, 200, ByName, fills: true),
            new("size", "Size", 170, 90, (a, b) => (a.Item.TotalBytes ?? -1).CompareTo(b.Item.TotalBytes ?? -1)),
            new("progress", "Progress", 170, 90, (a, b) => a.Progress.CompareTo(b.Progress), changesOften: true),
            new("speed", "Speed", 120, 90, (a, b) => Speed(a).CompareTo(Speed(b)), changesOften: true, indent: 16),
            new("timeLeft", "Time left", 90, 70, (a, b) => TimeLeft(a).CompareTo(TimeLeft(b)), changesOften: true),
            new("status", "Status", 100, 80, (a, b) => StatusRank(a).CompareTo(StatusRank(b))),
        ];
        return new DownloadColumns(columns, (a, b) => a.Item.CreatedAt.CompareTo(b.Item.CreatedAt));
    }

    public static DownloadColumns ForCompleted()
    {
        DownloadColumn[] columns =
        [
            new("name", "Name", 200, 200, ByName, fills: true),
            new("size", "Size", 140, 80, (a, b) => Size(a).CompareTo(Size(b))),
            new("finished", "Finished", 200, 110, (a, b) => Finished(a).CompareTo(Finished(b))),
        ];

        // Most recent first, unless the user picks otherwise.
        return new DownloadColumns(columns, (a, b) => Finished(b).CompareTo(Finished(a)), columns[2], ListSortDirection.Descending);
    }

    private static int ByName(DownloadViewModel a, DownloadViewModel b) =>
        string.Compare(a.Name, b.Name, CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering);

    private static double Speed(DownloadViewModel row) => row.IsDownloading ? row.Item.BytesPerSecond : -1;

    private static TimeSpan TimeLeft(DownloadViewModel row) =>
        row.IsDownloading && row.Item.EstimatedTimeRemaining is TimeSpan left ? left : TimeSpan.MaxValue;

    private static long Size(DownloadViewModel row) => row.Item.TotalBytes ?? row.Item.DownloadedBytes;

    private static DateTimeOffset Finished(DownloadViewModel row) => row.Item.CompletedAt ?? row.Item.CreatedAt;

    /// <summary>Busiest first: downloading, queued, paused, failed.</summary>
    private static int StatusRank(DownloadViewModel row) => row.Status switch
    {
        Core.Downloads.DownloadStatus.Downloading => 0,
        Core.Downloads.DownloadStatus.Queued => 1,
        Core.Downloads.DownloadStatus.Paused => 2,
        Core.Downloads.DownloadStatus.Failed => 3,
        _ => 4,
    };
}
