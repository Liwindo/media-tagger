using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Medientagger.App;

/// <summary>
/// A card that draws its own soft shadow: below it and a little around it, with gradients along the sides and round ones
/// at the corners, as part of the card's drawing. No effect: an effect renders into an extra surface on every frame while
/// a page scrolls (in software rendering a page of shadowed cards drops to a few frames per second), and on an element
/// with text it turns ClearType off. The colour comes from the palette (<c>CardShadowColor</c>); in the high-contrast
/// mode of Windows the palette and with it the shadow are left out. Only the card takes the mouse, not its shadow.
/// </summary>
public class CardBorder : Border
{
    /// <summary>How wide the shadow fades out around the card.</summary>
    public const double Blur = 28;

    /// <summary>How far the shadow sits below the card.</summary>
    public const double Depth = 8;

    /// <summary>Strength of the shadow from its solid part to its outer edge (a soft, bell-like fall-off).</summary>
    private static readonly (double Offset, double Share)[] Fade = [(0, 1), (0.35, 0.55), (0.7, 0.18), (1, 0)];

    public static readonly DependencyProperty ShadowColorProperty = DependencyProperty.Register(
        nameof(ShadowColor), typeof(Color), typeof(CardBorder),
        new FrameworkPropertyMetadata(Colors.Transparent, FrameworkPropertyMetadataOptions.AffectsRender));

    public CardBorder() => SetResourceReference(ShadowColorProperty, "CardShadowColor");

    /// <summary>The colour of the shadow at its strongest; transparent = no shadow.</summary>
    public Color ShadowColor
    {
        get => (Color)GetValue(ShadowColorProperty);
        set => SetValue(ShadowColorProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        ArgumentNullException.ThrowIfNull(dc);
        if (ShadowColor.A > 0 && RenderSize.Width > 0 && RenderSize.Height > 0)
        {
            DrawShadow(dc, RenderSize, CornerRadius.TopLeft, ShadowColor);
        }
        base.OnRender(dc);
    }

    /// <summary>The card's own area only: the shadow is drawn by the card but is not part of it for the mouse.</summary>
    protected override HitTestResult HitTestCore(PointHitTestParameters hitTestParameters)
    {
        ArgumentNullException.ThrowIfNull(hitTestParameters);
        return new Rect(RenderSize).Contains(hitTestParameters.HitPoint) ? base.HitTestCore(hitTestParameters) : null!;
    }

    /// <summary>
    /// The card's rectangle moved down by <see cref="Depth"/>: solid inside, fading out over <see cref="Blur"/> across
    /// its edge; the part under the card is left out, so a card that is not fully opaque does not get darker.
    /// </summary>
    private static void DrawShadow(DrawingContext dc, Size size, double radius, Color color)
    {
        var inset = Math.Min(Math.Max(radius, Blur / 2), Math.Min(size.Width, size.Height) / 2);
        var band = inset + (Blur / 2);
        var solid = new Rect(inset, Depth + inset, size.Width - (2 * inset), size.Height - (2 * inset));
        var outer = Rect.Inflate(solid, band, band);
        var clip = new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(outer), new RectangleGeometry(new Rect(size), radius, radius));
        clip.Freeze();
        dc.PushClip(clip);
        var (x0, x1, x2) = (outer.Left, solid.Left, solid.Right);
        var (y0, y1, y2) = (outer.Top, solid.Top, solid.Bottom);
        dc.DrawRectangle(Frozen(new SolidColorBrush(color)), null, solid);
        // sides: from the solid part outwards
        dc.DrawRectangle(Side(color, new Point(0, 1), new Point(0, 0)), null, new Rect(x1, y0, solid.Width, band));
        dc.DrawRectangle(Side(color, new Point(0, 0), new Point(0, 1)), null, new Rect(x1, y2, solid.Width, band));
        dc.DrawRectangle(Side(color, new Point(1, 0), new Point(0, 0)), null, new Rect(x0, y1, band, solid.Height));
        dc.DrawRectangle(Side(color, new Point(0, 0), new Point(1, 0)), null, new Rect(x2, y1, band, solid.Height));
        // corners: round, centred on the corner of the solid part
        dc.DrawRectangle(Corner(color, 1, 1), null, new Rect(x0, y0, band, band));
        dc.DrawRectangle(Corner(color, 0, 1), null, new Rect(x2, y0, band, band));
        dc.DrawRectangle(Corner(color, 1, 0), null, new Rect(x0, y2, band, band));
        dc.DrawRectangle(Corner(color, 0, 0), null, new Rect(x2, y2, band, band));
        dc.Pop();
    }

    private static Brush Side(Color color, Point from, Point to) => Frozen(new LinearGradientBrush(Stops(color), from, to));

    private static Brush Corner(Color color, double x, double y) => Frozen(new RadialGradientBrush(Stops(color))
    {
        Center = new Point(x, y), GradientOrigin = new Point(x, y), RadiusX = 1, RadiusY = 1,
    });

    private static GradientStopCollection Stops(Color color)
    {
        var stops = new GradientStopCollection();
        foreach (var (offset, share) in Fade)
        {
            stops.Add(new GradientStop(Color.FromArgb((byte)Math.Round(color.A * share), color.R, color.G, color.B), offset));
        }
        return stops;
    }

    private static Brush Frozen(Brush brush)
    {
        brush.Freeze();
        return brush;
    }
}
