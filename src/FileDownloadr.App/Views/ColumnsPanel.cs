using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using FileDownloadr.App.ViewModels;

namespace FileDownloadr.App.Views;

/// <summary>
/// Lays its children out in the columns of a <see cref="DownloadColumns"/>, so a list's header and every row line up
/// and follow the widths as the user drags them. Children say which column they're in with <c>ColumnsPanel.Column</c>.
/// The column that fills takes whatever width the others leave.
/// </summary>
public class ColumnsPanel : Panel
{
    public static readonly StyledProperty<DownloadColumns?> ColumnsProperty =
        AvaloniaProperty.Register<ColumnsPanel, DownloadColumns?>(nameof(Columns));

    public static readonly AttachedProperty<int> ColumnProperty =
        AvaloniaProperty.RegisterAttached<ColumnsPanel, Control, int>("Column");

    private DownloadColumns? _watched;

    static ColumnsPanel() => AffectsMeasure<ColumnsPanel>(ColumnsProperty);

    public DownloadColumns? Columns
    {
        get => GetValue(ColumnsProperty);
        set => SetValue(ColumnsProperty, value);
    }

    public static int GetColumn(Control control) => control.GetValue(ColumnProperty);

    public static void SetColumn(Control control, int value) => control.SetValue(ColumnProperty, value);

    /// <summary>The left edge and width of each column, for a panel this wide.</summary>
    public (double X, double Width)[] Layout(double width)
    {
        var columns = Columns?.Columns ?? [];
        double fixedWidth = columns.Where(c => !c.Fills).Sum(c => c.Width);
        double fill = double.IsFinite(width) ? width - fixedWidth : 0;
        var result = new (double, double)[columns.Count];
        double x = 0;
        for (int i = 0; i < columns.Count; i++)
        {
            double w = columns[i].Fills ? Math.Max(columns[i].Width, fill) : columns[i].Width;
            result[i] = (x, w);
            x += w;
        }

        return result;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var layout = Layout(availableSize.Width);
        double height = 0;
        foreach (var child in Children)
        {
            var (_, width) = Cell(layout, child);
            child.Measure(new Size(width, availableSize.Height));
            height = Math.Max(height, child.DesiredSize.Height);
        }

        double total = layout.Length > 0 ? layout[^1].X + layout[^1].Width : 0;
        return new Size(double.IsFinite(availableSize.Width) ? Math.Min(total, availableSize.Width) : total, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var layout = Layout(finalSize.Width);
        foreach (var child in Children)
        {
            var (x, width) = Cell(layout, child);
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
        }

        return finalSize;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ColumnsProperty && this.IsAttachedToVisualTree())
            Watch(Columns);
    }

    // Only watch the widths while on screen, so recycled rows don't stay subscribed (and alive) forever.
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Watch(Columns);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        Watch(null);
    }

    private static (double X, double Width) Cell((double X, double Width)[] layout, Control child)
    {
        int column = GetColumn(child);
        return column >= 0 && column < layout.Length ? layout[column] : (0, 0);
    }

    private void Watch(DownloadColumns? columns)
    {
        if (_watched is not null)
        {
            foreach (var column in _watched.Columns)
                column.PropertyChanged -= OnColumnChanged;
        }

        _watched = columns;
        if (columns is not null)
        {
            foreach (var column in columns.Columns)
                column.PropertyChanged += OnColumnChanged;
        }

        InvalidateMeasure();
    }

    private void OnColumnChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DownloadColumn.Width))
            InvalidateMeasure();
    }
}

/// <summary>
/// A list's column headers: click one to sort by it (again to reverse, a third time for the usual order), and drag
/// the boundary between two to resize them.
/// </summary>
public sealed class ColumnHeaderRow : ColumnsPanel
{
    private const double GripWidth = 9;

    private int _dragging = -1;
    private double _lastX;

    /// <summary>The user let go of a boundary they were dragging; time to remember the widths.</summary>
    public event EventHandler? ResizeFinished;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ColumnsProperty)
            Build();
    }

    private void Build()
    {
        Children.Clear();
        var columns = Columns?.Columns ?? [];
        for (int i = 0; i < columns.Count; i++)
        {
            var column = columns[i];
            var arrow = new TextBlock { FontSize = 8, VerticalAlignment = VerticalAlignment.Center };
            arrow.Bind(TextBlock.TextProperty, new Binding(nameof(DownloadColumn.SortArrow)) { Source = column });
            var header = new Button
            {
                Name = "Header_" + column.Key,
                Classes = { "columnHeader" },
                Command = column.SortCommand,
                Margin = new Thickness(column.Indent - 6, 0, 0, 0),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    Children = { new TextBlock { Text = column.Header, Classes = { "secondary" } }, arrow },
                },
            };
            ToolTip.SetTip(header, $"Sort by {column.Header.ToLowerInvariant()}");
            SetColumn(header, i);
            Children.Add(header);

            if (i > 0)
            {
                var grip = new Border
                {
                    Name = "Grip_" + column.Key,
                    Classes = { "columnGrip" },
                    Width = GripWidth,
                    Background = Brushes.Transparent,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Margin = new Thickness(-GripWidth / 2, 0, 0, 0),
                    Cursor = new Cursor(StandardCursorType.SizeWestEast),
                    Child = new Border { Width = 1, Margin = new Thickness(0, 4) },
                };
                int boundary = i;
                grip.PointerPressed += (_, e) => StartDrag(boundary, e);
                grip.PointerMoved += (_, e) => Drag(e);
                grip.PointerReleased += (_, e) => EndDrag(e);
                grip.PointerCaptureLost += (_, _) => _dragging = -1;
                SetColumn(grip, i);
                Children.Add(grip);
            }
        }
    }

    private void StartDrag(int boundary, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _dragging = boundary;
        _lastX = e.GetPosition(this).X;
        e.Pointer.Capture((IInputElement?)e.Source);
        e.Handled = true;
    }

    private void Drag(PointerEventArgs e)
    {
        if (_dragging < 0 || Columns is null)
            return;
        _lastX += Columns.DragBoundary(_dragging, e.GetPosition(this).X - _lastX);
        e.Handled = true;
    }

    private void EndDrag(PointerReleasedEventArgs e)
    {
        if (_dragging < 0)
            return;
        _dragging = -1;
        e.Pointer.Capture(null);
        e.Handled = true;
        ResizeFinished?.Invoke(this, EventArgs.Empty);
    }
}
