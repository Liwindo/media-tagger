using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Medientagger.App;

/// <summary>
/// Whether the window moves: only while Windows shows animation effects (<see cref="SystemParameters.ClientAreaAnimation"/>)
/// and never while a test waits for a still window. Nothing the user needs depends on a movement; without it every
/// element simply stands at its end position.
/// </summary>
public static class Motion
{
    /// <summary>No movement at all: set by the test bench, and by the UI tests through their switch.</summary>
    public static bool Still { get; set; }

    public static bool Allowed => !Still && SystemParameters.ClientAreaAnimation;

    /// <summary>How long a card takes to rise under the pointer and to settle again.</summary>
    public static readonly Duration LiftTime = new(TimeSpan.FromMilliseconds(180));

    /// <summary>How far it rises, in device-independent pixels.</summary>
    public const double LiftHeight = 3;

    /// <summary>"True": the element rises a little while the pointer is over it.</summary>
    public static readonly DependencyProperty LiftProperty = DependencyProperty.RegisterAttached(
        "Lift", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnLiftChanged));

    public static bool GetLift(DependencyObject element) => (bool)element.GetValue(LiftProperty);

    public static void SetLift(DependencyObject element, bool value) => element.SetValue(LiftProperty, value);

    private static void OnLiftChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element)
        {
            return;
        }
        element.MouseEnter -= Rise;
        element.MouseLeave -= Settle;
        if ((bool)e.NewValue)
        {
            element.MouseEnter += Rise;
            element.MouseLeave += Settle;
        }
    }

    private static void Rise(object sender, MouseEventArgs e) => MoveTo((FrameworkElement)sender, -LiftHeight);

    private static void Settle(object sender, MouseEventArgs e) => MoveTo((FrameworkElement)sender, 0);

    /// <summary>Moves the element to <paramref name="y"/>; without movement it stays where layout put it.</summary>
    internal static void MoveTo(FrameworkElement element, double y)
    {
        var shift = element.RenderTransform as TranslateTransform;
        if (!Allowed)
        {
            if (shift is { IsFrozen: false })
            {
                shift.BeginAnimation(TranslateTransform.YProperty, null);
                shift.Y = 0;
            }
            return;
        }
        if (shift is null || shift.IsFrozen)
        {
            shift = new TranslateTransform();
            element.RenderTransform = shift;
        }
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(y, LiftTime) { EasingFunction = new QuadraticEase() });
    }
}
