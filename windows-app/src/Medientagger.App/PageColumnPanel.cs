using System.Windows;
using System.Windows.Controls;

namespace Medientagger.App;

/// <summary>
/// The column of a page of text and forms (style <c>PageColumn</c>): its content one below the other like a
/// <see cref="StackPanel"/>, as wide as the page allows up to the style's MaxWidth, whatever the content needs. A column as
/// wide as its content moved cards and buttons from state to state and from page to page (PageColumnTests).
/// </summary>
internal sealed class PageColumnPanel : StackPanel
{
    protected override Size MeasureOverride(Size constraint)
    {
        // the constraint already lies within MaxWidth and without the margin; asking for all of it keeps the column at the
        // full width when the style aligns it to the left
        var size = base.MeasureOverride(constraint);
        return double.IsInfinity(constraint.Width) ? size : new Size(Math.Max(size.Width, constraint.Width), size.Height);
    }
}
