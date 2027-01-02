using System.Windows;
using System.Windows.Controls;

namespace Medientagger.App;

/// <summary>
/// The box of a check box beside the first line of its content, like the circle of a radio button. The Fluent template
/// centres the box over the whole content, so an option with a hint below its name (Styles.xaml: OptionHint) had its
/// box beside the hint. The template part keeps its look; only its alignment and offset (CheckGlyphTop) change, and its
/// corners (CheckBoxCornerRadius): the template takes the app's rounder ControlCornerRadius, which made the box a circle.
/// </summary>
public static class CheckBoxGlyph
{
    private const string Part = "ControlBorderIconPresenter";
    private const string StrokePart = "StrokeBorder";
    private static bool _registered;

    /// <summary>Applies the alignment to every check box of the application from its first layout on (call once at start).</summary>
    public static void AlignToFirstLine()
    {
        if (_registered)
        {
            return;
        }
        _registered = true;
        EventManager.RegisterClassHandler(typeof(CheckBox), FrameworkElement.SizeChangedEvent, new SizeChangedEventHandler((sender, _) => Align((CheckBox)sender)));
    }

    /// <summary>Moves the box of <paramref name="box"/> to the top, beside the first line (no-op without the Fluent part).</summary>
    public static void Align(CheckBox box)
    {
        ArgumentNullException.ThrowIfNull(box);
        if (box.Template?.FindName(Part, box) is FrameworkElement glyph && glyph.VerticalAlignment != VerticalAlignment.Top)
        {
            glyph.VerticalAlignment = VerticalAlignment.Top;
            glyph.SetResourceReference(FrameworkElement.MarginProperty, "CheckGlyphTop");
            // the box's fill and, drawn by its own element, the stroke of an empty box
            foreach (var frame in new[] { glyph, box.Template.FindName(StrokePart, box) }.OfType<Border>())
            {
                frame.SetResourceReference(Border.CornerRadiusProperty, "CheckBoxCornerRadius");
            }
        }
    }
}
