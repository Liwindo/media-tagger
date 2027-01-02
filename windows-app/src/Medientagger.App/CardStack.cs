using System.Windows;
using System.Windows.Controls;

namespace Medientagger.App;

/// <summary>
/// The cards and message boxes of a page one below the other, <see cref="Spacing"/> apart (XAML: the resource
/// <c>CardGap</c>). Only what is shown takes part: a collapsed box or an empty host gets no gap, so the gaps stay equal
/// whichever boxes a state shows and the cards set no margins of their own.
/// </summary>
internal sealed class CardStack : Panel
{
    public static readonly DependencyProperty SpacingProperty = DependencyProperty.Register(
        nameof(Spacing), typeof(double), typeof(CardStack), new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double Spacing
    {
        get => (double)GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    public static readonly DependencyProperty FillLastProperty = DependencyProperty.Register(
        nameof(FillLast), typeof(bool), typeof(CardStack), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsArrange));

    /// <summary>
    /// The last child, while it is shown, takes the rest of the height the stack is given (the folder tree above the
    /// page's footer); a box shown in its place keeps its own height.
    /// </summary>
    public bool FillLast
    {
        get => (bool)GetValue(FillLastProperty);
        set => SetValue(FillLastProperty, value);
    }

    private static bool Shown(UIElement child) => child.Visibility != Visibility.Collapsed && child.DesiredSize.Height > 0;

    protected override Size MeasureOverride(Size availableSize)
    {
        var inner = new Size(availableSize.Width, double.PositiveInfinity);
        double height = 0, width = 0;
        var any = false;
        foreach (UIElement child in InternalChildren)
        {
            child.Measure(inner);
            if (!Shown(child))
            {
                continue;
            }
            height += child.DesiredSize.Height + (any ? Spacing : 0);
            width = Math.Max(width, child.DesiredSize.Width);
            any = true;
        }
        return new Size(double.IsInfinity(availableSize.Width) ? width : Math.Min(width, availableSize.Width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double y = 0;
        var any = false;
        for (var i = 0; i < InternalChildren.Count; i++)
        {
            var child = InternalChildren[i];
            if (!Shown(child))
            {
                child.Arrange(new Rect(0, y, finalSize.Width, 0));
                continue;
            }
            y += any ? Spacing : 0;
            var height = FillLast && i == InternalChildren.Count - 1 ? Math.Max(child.DesiredSize.Height, finalSize.Height - y) : child.DesiredSize.Height;
            child.Arrange(new Rect(0, y, finalSize.Width, height));
            y += height;
            any = true;
        }
        return finalSize;
    }
}
