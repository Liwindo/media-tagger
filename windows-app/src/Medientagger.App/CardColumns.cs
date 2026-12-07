using System.Windows;
using System.Windows.Controls;

namespace Medientagger.App;

/// <summary>
/// Cards side by side while each column keeps at least <see cref="MinColumnWidth"/>, otherwise one below the other
/// (wrapping instead of fixed columns). Columns share the width equally; the cards of one row get the
/// height of the tallest, so their edges line up. <see cref="Spacing"/> is the gap between columns and between rows.
/// </summary>
internal sealed class CardColumns : Panel
{
    public static readonly DependencyProperty MaxColumnsProperty = DependencyProperty.Register(
        nameof(MaxColumns), typeof(int), typeof(CardColumns), new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty MinColumnWidthProperty = DependencyProperty.Register(
        nameof(MinColumnWidth), typeof(double), typeof(CardColumns), new FrameworkPropertyMetadata(360.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(CardColumns), new FrameworkPropertyMetadata(16.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public int MaxColumns
    {
        get => (int)GetValue(MaxColumnsProperty);
        set => SetValue(MaxColumnsProperty, value);
    }

    public double MinColumnWidth
    {
        get => (double)GetValue(MinColumnWidthProperty);
        set => SetValue(MinColumnWidthProperty, value);
    }

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>How many columns fit into <paramref name="width"/> (at least one, at most <see cref="MaxColumns"/> and the cards shown).</summary>
    public int ColumnsFor(double width)
    {
        var cards = Visible().Count;
        var fit = double.IsInfinity(width) ? MaxColumns : (int)Math.Floor((width + Spacing) / (MinColumnWidth + Spacing));
        return Math.Max(1, Math.Min(Math.Min(fit, MaxColumns), Math.Max(cards, 1)));
    }

    private List<UIElement> Visible() => [.. InternalChildren.Cast<UIElement>().Where(c => c.Visibility != Visibility.Collapsed)];

    private double ColumnWidth(double width, int columns) => Math.Max(0, (width - (Spacing * (columns - 1))) / columns);

    protected override Size MeasureOverride(Size availableSize)
    {
        var cards = Visible();
        foreach (var hidden in InternalChildren.Cast<UIElement>().Where(c => c.Visibility == Visibility.Collapsed))
        {
            hidden.Measure(default);
        }
        var columns = ColumnsFor(availableSize.Width);
        var columnWidth = double.IsInfinity(availableSize.Width) ? double.PositiveInfinity : ColumnWidth(availableSize.Width, columns);
        double height = 0, widest = 0;
        for (var start = 0; start < cards.Count; start += columns)
        {
            double row = 0;
            foreach (var card in cards.Skip(start).Take(columns))
            {
                card.Measure(new Size(columnWidth, double.PositiveInfinity));
                row = Math.Max(row, card.DesiredSize.Height);
                widest = Math.Max(widest, card.DesiredSize.Width);
            }
            height += row + (start > 0 ? Spacing : 0);
        }
        var width = double.IsInfinity(availableSize.Width) ? (widest * columns) + (Spacing * (columns - 1)) : availableSize.Width;
        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var cards = Visible();
        var columns = ColumnsFor(finalSize.Width);
        var columnWidth = ColumnWidth(finalSize.Width, columns);
        double y = 0;
        for (var start = 0; start < cards.Count; start += columns)
        {
            var rowCards = cards.Skip(start).Take(columns).ToList();
            var row = rowCards.Max(c => c.DesiredSize.Height);
            for (var i = 0; i < rowCards.Count; i++)
            {
                rowCards[i].Arrange(new Rect(i * (columnWidth + Spacing), y, columnWidth, row));
            }
            y += row + Spacing;
        }
        return finalSize;
    }
}
