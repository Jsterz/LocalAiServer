using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace LocalAiServer;

/// <summary>
/// Lays cards out in a responsive grid: when the available width can hold full-width
/// cards (<see cref="MaxColumnWidth"/>), cards sit side by side; when it cannot, the
/// next card wraps onto a new row instead of squeezing cards narrower and clipping
/// their content. Cards flow left to right and wrap to the next row when the current
/// row is full. When the balanced layout would be taller than the visible page, the
/// panel switches to a column count that fits the viewport height so every card
/// (bottom corners included) shows in full; scrolling remains the fallback when
/// nothing fits.
///
/// <para>Every card in a row shares that row's height, so a short card never looks cut
/// off next to a taller neighbour.</para>
///
/// <para><see cref="SpanProperty"/>: 1 = normal card, 0 (or less) = full row.
/// <see cref="OrderProperty"/>: optional display order; defaults to the XAML child order.</para>
/// </summary>
public sealed class ResponsiveCardPanel : Panel
{
    public static readonly DependencyProperty MinColumnWidthProperty = DependencyProperty.Register(
        nameof(MinColumnWidth), typeof(double), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(380d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MaxColumnWidthProperty = DependencyProperty.Register(
        nameof(MaxColumnWidth), typeof(double), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(560d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(
        nameof(MaxColumns), typeof(int), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty ColumnGapProperty = DependencyProperty.Register(
        nameof(ColumnGap), typeof(double), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(14d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty CenterContentProperty = DependencyProperty.Register(
        nameof(CenterContent), typeof(bool), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(true, FrameworkPropertyMetadataOptions.AffectsArrange));

    public static readonly DependencyProperty BalanceRowsProperty = DependencyProperty.Register(
        nameof(BalanceRows), typeof(bool), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpanProperty = DependencyProperty.RegisterAttached(
        "Span", typeof(int), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(1, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    public static readonly DependencyProperty OrderProperty = DependencyProperty.RegisterAttached(
        "Order", typeof(int), typeof(ResponsiveCardPanel),
        new FrameworkPropertyMetadata(-1, FrameworkPropertyMetadataOptions.AffectsParentMeasure));

    /// <summary>
    /// Narrowest a card may become only when the panel itself is narrower than
    /// <see cref="MaxColumnWidth"/>; otherwise columns are sized from MaxColumnWidth so
    /// cards wrap to a new row instead of shrinking below their full width.
    /// </summary>
    public double MinColumnWidth
    {
        get => (double)GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    /// <summary>Full card width; extra space becomes another column or stays empty, and a card that would not fit at this width wraps to a new row.</summary>
    public double MaxColumnWidth
    {
        get => (double)GetValue(MaxColumnWidthProperty);
        set => SetValue(MaxColumnWidthProperty, value);
    }

    /// <summary>Maximum number of side-by-side cards.</summary>
    public int MaxColumns
    {
        get => (int)GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    /// <summary>Horizontal space between columns.</summary>
    public double ColumnGap
    {
        get => (double)GetValue(ColumnGapProperty);
        set => SetValue(ColumnGapProperty, value);
    }

    /// <summary>
    /// When the cards use less width than is available (because each card is capped at
    /// <see cref="MaxColumnWidth"/>), center the block instead of leaving all the extra
    /// space on the right.
    /// </summary>
    public bool CenterContent
    {
        get => (bool)GetValue(CenterContentProperty);
        set => SetValue(CenterContentProperty, value);
    }

    /// <summary>
    /// Prefer a column count that fills every row evenly, so four cards show 2×2 rather
    /// than 3+1, and five show 3+2 rather than 4+1. Only counts that fit the width are
    /// used, and a lone card on the last row is avoided whenever another multi-column
    /// count fits. The height-fitting fallback never switches to an unbalanced count.
    /// </summary>
    public bool BalanceRows
    {
        get => (bool)GetValue(BalanceRowsProperty);
        set => SetValue(BalanceRowsProperty, value);
    }

    public static int GetSpan(DependencyObject element) => (int)element.GetValue(SpanProperty);

    public static void SetSpan(DependencyObject element, int value) => element.SetValue(SpanProperty, value);

    public static int GetOrder(DependencyObject element) => (int)element.GetValue(OrderProperty);

    public static void SetOrder(DependencyObject element, int value) => element.SetValue(OrderProperty, value);

    // Column choice from the last Measure pass (which may pick a height-fitting layout).
    // Arrange reuses it so both passes agree on column widths for a given panel width.
    private int _chosenColumns;
    private double _chosenWidth = double.NaN;
    private double _chosenColumnWidth;

    // The enclosing page scroller whose ViewportHeight the height fit is based on, and
    // the viewport height the last Measure pass actually saw. That height is only known
    // after the scroller's first Arrange (and only updates on Arrange), so a Measure
    // pass can run with it unknown (0) or stale (the previous window size). Watching
    // the scroller and invalidating measure when its viewport height changes makes the
    // next pass re-run the fit with the correct height instead of leaving cards clipped
    // at the fold until the window happens to be resized again.
    private ScrollViewer? _viewportWatcher;
    private double _measuredViewportHeight;

    public ResponsiveCardPanel()
    {
        Unloaded += DetachViewportWatcher;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var children = GetOrderedChildren();
        var itemCount = children.Count(child => child.Visibility != Visibility.Collapsed);
        var gap = Math.Max(0, ColumnGap);
        var childHeight = double.IsInfinity(availableSize.Height)
            ? double.PositiveInfinity
            : Math.Max(0, availableSize.Height);

        var (columns, columnWidth) = ResolveColumns(availableSize.Width, itemCount);
        var (height, usedWidth) = MeasureLayout(children, columns, columnWidth, childHeight, gap);

        // If the balanced layout is taller than the visible page, try other column
        // counts (balanced ones first) so every card can show its full height, bottom
        // corners included, instead of being cut off at the fold. Only when no layout
        // fits the viewport height do we fall back to scrolling.
        var viewportHeight = GetViewportHeight();
        if (!double.IsInfinity(viewportHeight))
            _measuredViewportHeight = viewportHeight;
        if (height > viewportHeight && itemCount > 1
            && !double.IsInfinity(availableSize.Width) && !double.IsNaN(availableSize.Width) && availableSize.Width > 0)
        {
            var widthFit = WidthFitColumns(availableSize.Width);
            var candidates = Enumerable.Range(1, widthFit)
                .Where(candidate => candidate != columns)
                .Where(candidate => !BalanceRows || IsBalancedColumnCount(candidate, itemCount))
                .OrderByDescending(candidate => itemCount % candidate == 0)
                .ThenByDescending(candidate => candidate);

            var fitted = false;
            foreach (var candidate in candidates)
            {
                var candidateWidth = ColumnWidthFor(availableSize.Width, candidate);
                var (candidateHeight, candidateUsedWidth) = MeasureLayout(children, candidate, candidateWidth, childHeight, gap);
                if (candidateHeight <= viewportHeight)
                {
                    columns = candidate;
                    columnWidth = candidateWidth;
                    height = candidateHeight;
                    usedWidth = candidateUsedWidth;
                    fitted = true;
                    break;
                }
            }

            if (!fitted)
            {
                // Children were last measured at a rejected candidate width; measure the
                // chosen layout again so Arrange sees matching desired sizes.
                (columns, columnWidth) = ResolveColumns(availableSize.Width, itemCount);
                (height, usedWidth) = MeasureLayout(children, columns, columnWidth, childHeight, gap);
            }
        }

        _chosenColumns = columns;
        _chosenWidth = availableSize.Width;
        _chosenColumnWidth = columnWidth;

        var width = double.IsInfinity(availableSize.Width) ? usedWidth : availableSize.Width;
        return new Size(width, height);
    }

    private (double Height, double UsedWidth) MeasureLayout(
        List<UIElement> children, int columns, double columnWidth, double childHeight, double gap)
    {
        double rowTop = 0;
        double rowHeight = 0;
        double usedWidth = 0;
        var column = 0;

        foreach (var child in children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;

            var margin = GetMargin(child);
            var span = ResolveSpan(child, columns);

            if (column + span > columns)
            {
                rowTop += rowHeight;
                rowHeight = 0;
                column = 0;
            }

            var cellWidth = span * columnWidth + (span - 1) * gap;
            var childWidth = Math.Max(0, cellWidth - margin.Left - margin.Right);
            child.Measure(new Size(childWidth, childHeight));

            rowHeight = Math.Max(rowHeight, child.DesiredSize.Height);
            usedWidth = Math.Max(usedWidth, column * (columnWidth + gap) + cellWidth);
            column += span;
        }

        return (rowTop + rowHeight, usedWidth);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var children = GetOrderedChildren();
        var itemCount = children.Count(child => child.Visibility != Visibility.Collapsed);
        // Reuse the column choice from Measure (it may have height-fitted); fall back to
        // the width-based choice when Measure ran at a different width.
        var (columns, columnWidth) = _chosenColumns > 0
            && !double.IsNaN(_chosenWidth)
            && Math.Abs(_chosenWidth - finalSize.Width) < 0.5
            ? (_chosenColumns, _chosenColumnWidth)
            : ResolveColumns(finalSize.Width, itemCount);
        var gap = Math.Max(0, ColumnGap);

        // Right edge of the used block, so the whole grid can be centered when capped.
        var usedWidth = CenterContent && !double.IsInfinity(finalSize.Width)
            ? MeasureUsedWidth(children, columns, columnWidth, gap)
            : 0;

        var offsetX = CenterContent && usedWidth > 0
            ? Math.Max(0, (finalSize.Width - usedWidth) / 2)
            : 0;

        var row = new List<(UIElement Child, int Column, int Span, Thickness Margin)>();
        var column = 0;
        var rowTop = 0d;

        void ArrangeRow()
        {
            if (row.Count == 0) return;

            // The whole row grows to its tallest card, so shorter cards are not left
            // looking chopped off next to a taller neighbour.
            var rowHeight = row.Max(item => item.Child.DesiredSize.Height);

            foreach (var item in row)
            {
                var cellWidth = item.Span * columnWidth + (item.Span - 1) * gap;

                // The rect passed to Arrange INCLUDES the child's margin: the layout
                // system strips the margin itself when computing the child's final
                // size (this is what StackPanel does). Subtracting the margins here
                // as well would strip them twice, rendering every card shorter than
                // its content by its bottom margin, the last item inside each card
                // then ends flush with (chopped by) the card's bottom border.
                item.Child.Arrange(new Rect(
                    offsetX + item.Column * (columnWidth + gap),
                    rowTop,
                    cellWidth,
                    rowHeight));
            }

            rowTop += rowHeight;
            row.Clear();
        }

        foreach (var child in children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;

            var span = ResolveSpan(child, columns);
            if (column + span > columns)
            {
                ArrangeRow();
                column = 0;
            }

            row.Add((child, column, span, GetMargin(child)));
            column += span;
        }

        ArrangeRow();
        return finalSize;
    }

    private double MeasureUsedWidth(List<UIElement> children, int columns, double columnWidth, double gap)
    {
        double usedWidth = 0;
        double rowRight = 0;
        var column = 0;

        foreach (var child in children)
        {
            if (child.Visibility == Visibility.Collapsed) continue;

            var span = ResolveSpan(child, columns);
            if (column + span > columns)
            {
                usedWidth = Math.Max(usedWidth, rowRight);
                rowRight = 0;
                column = 0;
            }

            rowRight = Math.Max(rowRight, column * (columnWidth + gap) + span * columnWidth + (span - 1) * gap);
            column += span;
        }

        return Math.Max(usedWidth, rowRight);
    }

    private List<UIElement> GetOrderedChildren()
    {
        // Explicit Order wins; otherwise fall back to the XAML child order.
        return InternalChildren
            .Cast<UIElement>()
            .Select((child, index) => new
            {
                Child = child,
                Index = index,
                Order = GetOrder(child) >= 0 ? GetOrder(child) : index
            })
            .OrderBy(item => item.Order)
            .ThenBy(item => item.Index)
            .Select(item => item.Child)
            .ToList();
    }

    private (int Columns, double Width) ResolveColumns(double availableWidth, int itemCount)
    {
        var widthFit = WidthFitColumns(availableWidth);
        var columns = BalancedColumns(widthFit, itemCount, BalanceRows);
        return (columns, ColumnWidthFor(availableWidth, columns));
    }

    /// <summary>
    /// Column count to use for <paramref name="itemCount"/> cards when the panel can fit
    /// up to <paramref name="widthFit"/> full-width columns. When <paramref name="balanceRows"/>
    /// is on, this first prefers a count that divides the cards evenly (4 cards at 3
    /// available columns → 2×2), then the widest count that avoids a lone card on the
    /// last row (5 cards at 4 available columns → 3+2 rather than 4+1).
    /// </summary>
    internal static int BalancedColumns(int widthFit, int itemCount, bool balanceRows)
    {
        var columns = Math.Max(1, widthFit);
        if (!balanceRows || itemCount <= 1) return columns;

        for (var candidate = columns; candidate >= 2; candidate--)
        {
            if (itemCount % candidate == 0) return candidate;
        }

        for (var candidate = columns; candidate >= 2; candidate--)
        {
            if (IsBalancedColumnCount(candidate, itemCount)) return candidate;
        }

        return columns;
    }

    /// <summary>
    /// True when <paramref name="columns"/> does not leave a single orphaned card on the
    /// last row (3 columns for 4 cards = 3+1 is rejected; 2 columns = 2+2 is fine).
    /// A single-column stack is always allowed.
    /// </summary>
    internal static bool IsBalancedColumnCount(int columns, int itemCount)
    {
        if (columns <= 1 || itemCount <= 1) return true;
        if (itemCount <= columns) return true;
        return itemCount % columns != 1;
    }

    private int WidthFitColumns(double availableWidth)
    {
        // Fit full-width cards (MaxColumnWidth), not squeezed ones: when two cards at
        // their designed width do not fit, the second card goes on a new row instead
        // of being clipped. MinColumnWidth only acts as the floor for the max below.
        var target = Math.Max(Math.Max(1, MinColumnWidth), MaxColumnWidth);
        return ColumnsThatFit(availableWidth, target, ColumnGap, MaxColumns);
    }

    /// <summary>
    /// Number of full-width cards that fit side by side in <paramref name="availableWidth"/>.
    /// A card that would need to shrink below <paramref name="cardWidth"/> wraps to the next row.
    /// </summary>
    internal static int ColumnsThatFit(double availableWidth, double cardWidth, double gap, int maxColumns)
    {
        var target = Math.Max(1, cardWidth);
        var spacing = Math.Max(0, gap);
        if (double.IsInfinity(availableWidth) || double.IsNaN(availableWidth) || availableWidth <= 0)
            return 1;

        var columns = (int)Math.Floor((availableWidth + spacing) / (target + spacing));
        return Math.Clamp(columns, 1, Math.Max(1, maxColumns));
    }

    private double ColumnWidthFor(double availableWidth, int columns)
    {
        var min = Math.Max(1, MinColumnWidth);
        var max = Math.Max(min, MaxColumnWidth);
        var gap = Math.Max(0, ColumnGap);

        if (double.IsInfinity(availableWidth) || double.IsNaN(availableWidth) || availableWidth <= 0)
            return max;

        var width = (availableWidth - (columns - 1) * gap) / columns;
        return Math.Min(max, Math.Max(0, width));
    }

    /// <summary>
    /// Visible height of the enclosing page scroller, or infinity when not in one (or when
    /// the scroller has not been arranged yet, so its viewport height is still unknown).
    /// Also (re)attaches the viewport watcher, so a height learned later, on the scroller's
    /// first Arrange or a window resize, invalidates this panel's measure instead of
    /// leaving the layout fitted to the old/unknown height.
    /// </summary>
    private double GetViewportHeight()
    {
        var viewer = FindViewport();
        EnsureViewportWatcher(viewer);
        return viewer is not null && viewer.ViewportHeight > 0
            ? viewer.ViewportHeight
            : double.PositiveInfinity;
    }

    private ScrollViewer? FindViewport()
    {
        for (var parent = VisualTreeHelper.GetParent(this); parent is not null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollViewer viewer)
                return viewer;
        }
        return null;
    }

    private void EnsureViewportWatcher(ScrollViewer? viewer)
    {
        if (ReferenceEquals(_viewportWatcher, viewer)) return;

        if (_viewportWatcher is not null)
            _viewportWatcher.ScrollChanged -= OnViewportScrollChanged;
        _viewportWatcher = viewer;
        if (_viewportWatcher is not null)
            _viewportWatcher.ScrollChanged += OnViewportScrollChanged;
    }

    private void DetachViewportWatcher(object? sender, RoutedEventArgs e)
    {
        if (_viewportWatcher is not null)
        {
            _viewportWatcher.ScrollChanged -= OnViewportScrollChanged;
            _viewportWatcher = null;
        }
    }

    private void OnViewportScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Only a viewport height different from the one the last Measure pass used can
        // change the fitting layout; plain scrolling keeps the same height and is ignored.
        if (e.ViewportHeight > 0 && e.ViewportHeight != _measuredViewportHeight)
            InvalidateMeasure();
    }

    private static int ResolveSpan(UIElement child, int columns)
    {
        var span = GetSpan(child);
        return span <= 0 ? columns : Math.Clamp(span, 1, columns);
    }

    /// <summary>
    /// Handles the mouse wheel for card pages. When the pointer is over an enabled
    /// drop-down (ComboBox), the wheel scrolls that control's items instead of the page;
    /// an open drop-down keeps its own list scrolling. A multiline text box that can
    /// still scroll in the wheel direction keeps the tick for itself. Every other tick
    /// scrolls the page <see cref="ScrollViewer"/> so cards below the fold stay reachable.
    /// </summary>
    public static void HandleMouseWheel(ScrollViewer viewer, MouseWheelEventArgs e)
    {
        if (viewer is null || e is null || e.Handled) return;

        if (e.OriginalSource is DependencyObject controlSource
            && FindAncestor<ComboBox>(controlSource, viewer) is { IsEnabled: true } combo)
        {
            // A drop-down keeps its own wheel: cycle the selection while closed (the
            // open list is scrolled by its own popup ScrollViewer) and never let the
            // page underneath scroll instead.
            if (combo.IsDropDownOpen)
            {
                e.Handled = true;
                return;
            }

            ScrollComboBoxSelection(combo, e.Delta);
            e.Handled = true;
            return;
        }

        if (viewer.ExtentHeight <= viewer.ViewportHeight) return;

        // Only a multiline text box that can still scroll keeps the tick; single-line
        // fields (which report a pixel or two of phantom scroll room) must not trap it.
        if (e.OriginalSource is DependencyObject source
            && FindAncestor<TextBoxBase>(source, viewer) is { } textBox
            && textBox is TextBox { AcceptsReturn: true }
            && textBox.VerticalScrollBarVisibility != ScrollBarVisibility.Disabled)
        {
            var canScrollUp = textBox.VerticalOffset > 1d;
            var canScrollDown = textBox.ExtentHeight - textBox.ViewportHeight - textBox.VerticalOffset > 1d;
            if ((e.Delta > 0 && canScrollUp) || (e.Delta < 0 && canScrollDown)) return;
        }

        var lines = Math.Max(1, SystemParameters.WheelScrollLines);
        viewer.ScrollToVerticalOffset(viewer.VerticalOffset - e.Delta / 120d * lines * 16d);
        e.Handled = true;
    }

    /// <summary>Moves a closed drop-down's selection by the wheel notches (down = next item).</summary>
    private static void ScrollComboBoxSelection(ComboBox combo, int wheelDelta)
    {
        var count = combo.Items.Count;
        if (count == 0 || wheelDelta == 0) return;

        var steps = Math.Max(1, Math.Abs(wheelDelta) / 120) * (wheelDelta < 0 ? 1 : -1);
        var current = combo.SelectedIndex;
        var next = current < 0
            ? (steps > 0 ? 0 : count - 1)
            : Math.Clamp(current + steps, 0, count - 1);
        if (next != current) combo.SelectedIndex = next;
    }

    private static T? FindAncestor<T>(DependencyObject child, DependencyObject stopAt)
        where T : DependencyObject
    {
        for (var current = child; current is not null && current != stopAt; current = VisualTreeHelper.GetParent(current))
        {
            if (current is T match) return match;
        }
        return null;
    }

    private static Thickness GetMargin(UIElement child) =>
        child is FrameworkElement element ? element.Margin : new Thickness(0);
}
