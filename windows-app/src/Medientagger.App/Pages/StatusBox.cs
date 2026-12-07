using System.Windows;
using System.Windows.Controls;

namespace Medientagger.App.Pages;

/// <summary>
/// The outcome of an action as a message box (Assets/Styles.xaml) instead of a loose line of text. The
/// kind follows the sign the text starts with - "✓" success, "✗" critical, "⚠" caution, anything else info - so a
/// message keeps its sign (readable without colour) and its box at the same time; an empty text hides the box.
/// </summary>
internal static class StatusBox
{
    /// <summary>The box style for a message: SuccessBox, CriticalBox, CautionBox or InfoBox.</summary>
    public static string StyleFor(string text)
    {
        var t = text.TrimStart();
        return t.StartsWith('✓') ? "SuccessBox" : t.StartsWith('✗') ? "CriticalBox" : t.StartsWith('⚠') ? "CautionBox" : "InfoBox";
    }

    /// <summary>Shows <paramref name="text"/> in <paramref name="line"/> inside <paramref name="box"/>, styled by its sign.</summary>
    public static void Show(Border box, TextBlock line, string text)
    {
        line.Text = text;
        box.Style = (Style)box.FindResource(StyleFor(text));
        box.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
