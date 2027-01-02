using System.ComponentModel;
using System.Windows;
using System.Windows.Media;

namespace Medientagger.App;

/// <summary>
/// The app's dark palette (Assets/Palette.xaml) on top of the Fluent dark theme. It is merged last into the application
/// resources, so the Fluent keys it sets win over the theme. Before it comes a dictionary built at start: every brush of
/// the theme that Windows paints in its accent colour (check boxes, switches, progress bars, focus lines, links …) in the
/// app's accent family instead, so the window looks the same whatever accent Windows uses. In the high-contrast mode of
/// Windows both are left out and the system colours apply; a switch of that mode while the program runs adds or removes
/// them again. Styles refer to the palette's own keys through DynamicResource only, so they fall back to the system look.
/// </summary>
internal static class ThemePalette
{
    /// <summary>Where the palette lives.</summary>
    internal static readonly Uri Source = new("pack://application:,,,/Medientagger;component/Assets/Palette.xaml");

    /// <summary>The Fluent dark theme as WPF loads it (its accent brushes carry the accent colours of Windows).</summary>
    private static readonly Uri FluentDark = new("pack://application:,,,/PresentationFramework.Fluent;component/Themes/Fluent.Dark.xaml");

    /// <summary>Key that marks the dictionary of repainted accent brushes.</summary>
    internal const string AccentMarker = "MedientaggerAccentBrushes";

    /// <summary>The app's accent family, in the order of <see cref="SystemAccent"/>: the blues of the logo.</summary>
    internal static readonly Color[] AppAccent =
    [
        Color.FromRgb(0x0F, 0x6C, 0xBD), // accent
        Color.FromRgb(0x2A, 0x9B, 0xE6), Color.FromRgb(0x4C, 0xC2, 0xFF), Color.FromRgb(0x7F, 0xD6, 0xFF), // lighter 1-3
        Color.FromRgb(0x0B, 0x5A, 0x9E), Color.FromRgb(0x08, 0x48, 0x80), Color.FromRgb(0x06, 0x37, 0x60), // darker 1-3
    ];

    /// <summary>The accent colours of Windows: accent, lighter 1-3, darker 1-3.</summary>
    private static Color[] SystemAccent =>
    [
        SystemColors.AccentColor, SystemColors.AccentColorLight1, SystemColors.AccentColorLight2, SystemColors.AccentColorLight3,
        SystemColors.AccentColorDark1, SystemColors.AccentColorDark2, SystemColors.AccentColorDark3,
    ];

    /// <summary>Merges the palette unless high contrast is on and keeps it in step with that system setting.</summary>
    public static void Apply(Application app)
    {
        Update(app.Resources, SystemParameters.HighContrast);
        SystemParameters.StaticPropertyChanged += (_, e) => OnSystemChanged(app, e);
    }

    /// <summary>Adds the repainted accent brushes and the palette at the end of the merged dictionaries (high contrast off)
    /// or removes both (on).</summary>
    internal static void Update(ResourceDictionary resources, bool highContrast)
    {
        var merged = resources.MergedDictionaries;
        var present = merged.FirstOrDefault(d => d.Source == Source);
        var accent = merged.FirstOrDefault(d => d.Contains(AccentMarker));
        if (highContrast)
        {
            if (present is not null)
            {
                merged.Remove(present);
            }
            if (accent is not null)
            {
                merged.Remove(accent);
            }
        }
        else if (present is null)
        {
            if (accent is null)
            {
                merged.Add(AccentBrushes(new ResourceDictionary { Source = FluentDark }, SystemAccent));
            }
            merged.Add(new ResourceDictionary { Source = Source });
        }
    }

    /// <summary>
    /// Every brush and colour of the theme whose colour is one of the system accent colours, in the app's colour at the same
    /// place of the family; alpha and opacity stay. Brushes in other colours are not in the result.
    /// </summary>
    internal static ResourceDictionary AccentBrushes(ResourceDictionary theme, IReadOnlyList<Color> systemAccent)
    {
        var map = new Dictionary<(byte, byte, byte), Color>();
        for (var i = 0; i < systemAccent.Count && i < AppAccent.Length; i++)
        {
            map.TryAdd(Rgb(systemAccent[i]), AppAccent[i]);
        }
        var result = new ResourceDictionary { [AccentMarker] = true };
        foreach (var (key, value) in Entries(theme))
        {
            switch (value)
            {
                case Color color when map.TryGetValue(Rgb(color), out var app):
                    result[key] = WithAlpha(app, color.A);
                    break;
                case SolidColorBrush brush when map.TryGetValue(Rgb(brush.Color), out var app):
                    var solid = new SolidColorBrush(WithAlpha(app, brush.Color.A)) { Opacity = brush.Opacity };
                    solid.Freeze();
                    result[key] = solid;
                    break;
                case GradientBrush gradient when gradient.GradientStops.Any(s => map.ContainsKey(Rgb(s.Color))):
                    var copy = gradient.CloneCurrentValue();
                    foreach (var stop in copy.GradientStops)
                    {
                        if (map.TryGetValue(Rgb(stop.Color), out var mapped))
                        {
                            stop.Color = WithAlpha(mapped, stop.Color.A);
                        }
                    }
                    copy.Freeze();
                    result[key] = copy;
                    break;
            }
        }
        return result;
    }

    private static IEnumerable<(object Key, object Value)> Entries(ResourceDictionary dictionary)
    {
        foreach (var merged in dictionary.MergedDictionaries)
        {
            foreach (var entry in Entries(merged))
            {
                yield return entry;
            }
        }
        foreach (var key in dictionary.Keys)
        {
            yield return (key, dictionary[key]);
        }
    }

    private static (byte, byte, byte) Rgb(Color c) => (c.R, c.G, c.B);

    private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

    /// <summary>Whether the palette and the repainted accent brushes are merged into these resources.</summary>
    internal static bool IsApplied(ResourceDictionary resources) =>
        resources.MergedDictionaries.Any(d => d.Source == Source) && resources.MergedDictionaries.Any(d => d.Contains(AccentMarker));

    private static void OnSystemChanged(Application app, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            app.Dispatcher.BeginInvoke(() => Update(app.Resources, SystemParameters.HighContrast));
        }
    }
}
