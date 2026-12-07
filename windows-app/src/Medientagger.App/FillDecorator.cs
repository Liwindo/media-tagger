using System.Windows;
using System.Windows.Controls;

namespace Medientagger.App;

/// <summary>
/// A container whose content fills whatever room the layout gives it but asks for no more than its MinWidth/MinHeight.
/// Inside a page that scrolls when the window is too low, a preview picture or a long list would
/// otherwise ask for its full size (a picture 1024 px, every row of the list) and stretch the page; with this container
/// the page grows only to the minimum, the picture shrinks to the room and the list scrolls by itself.
/// <para>
/// The content is measured again with the room it really gets: measured only with the page's endless height, a list
/// believed it had room for every row - WPF then arranges it at its full height and cuts it off, so the rows below the
/// cut could not be scrolled to (review page with 30 files, analysis page with five two-line rows;
/// ReviewPageLayoutTests "many", AnalysisPageLayoutTests "trial").
/// </para>
/// </summary>
internal sealed class FillDecorator : Decorator
{
    protected override Size MeasureOverride(Size constraint)
    {
        // Only the minimum height: in a scrolling page the constraint is endless, and a virtualizing list measured with an
        // endless height builds every row (2,000 rows on the files page each time the splitter moved - the user has
        // about 12,000 files). The content gets its real room in ArrangeOverride anyway.
        Child?.Measure(new Size(constraint.Width, Math.Min(constraint.Height, MinHeight)));
        return default; // the framework raises this to MinWidth/MinHeight
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        if (Child is { } child)
        {
            child.Measure(arrangeSize); // the real room: a list now scrolls instead of being arranged taller and cut off
            child.Arrange(new Rect(arrangeSize));
        }
        return arrangeSize;
    }

    /// <summary>The decorator's own size never depends on its content (see <see cref="MeasureOverride"/>), so a content
    /// measured again in <see cref="ArrangeOverride"/> must not start a new layout pass (that would never end).</summary>
    protected override void OnChildDesiredSizeChanged(UIElement child)
    {
    }
}
