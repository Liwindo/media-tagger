using System.Windows.Controls;

namespace Medientagger.App.Pages;

/// <summary>The entries of a list box that a page fills again whenever it is shown.</summary>
internal static class ComboEntries
{
    /// <summary>
    /// Puts <paramref name="entries"/> into <paramref name="box"/> only when they differ from what it holds: new entries
    /// close a list the user has open and drop what it shows, also when the page reloads without the user's doing.
    /// </summary>
    public static void Set(ComboBox box, IReadOnlyList<string> entries)
    {
        if (box.ItemsSource is IEnumerable<string> old && old.SequenceEqual(entries, StringComparer.Ordinal))
        {
            return;
        }
        box.ItemsSource = entries;
    }
}
