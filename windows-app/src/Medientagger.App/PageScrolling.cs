using System.Windows;
using System.Windows.Controls;

namespace Medientagger.App;

/// <summary>Scrolls a page so that a card a link leads to stands at the top of the page, not wherever it was scrolled.</summary>
public static class PageScrolling
{
    /// <summary>The gap left above the card, like the page margin.</summary>
    private const double Above = 16;

    /// <summary>Scrolls <paramref name="page"/> until <paramref name="element"/> is at its top (as far as the page scrolls).</summary>
    public static void ToTop(ScrollViewer page, FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(element);
        page.UpdateLayout();
        var top = element.TransformToAncestor(page).Transform(new Point(0, 0)).Y;
        page.ScrollToVerticalOffset(Math.Max(0, page.VerticalOffset + top - Above));
    }
}
