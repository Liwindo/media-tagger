using System.Windows;

namespace Medientagger.App;

/// <summary>
/// Marks a text block as data (XAML: <c>app:LayoutMarks.Data="True"</c>): what a model read in a picture may be long and
/// shortened on purpose.
/// </summary>
public static class LayoutMarks
{
    public static readonly DependencyProperty DataProperty =
        DependencyProperty.RegisterAttached("Data", typeof(bool), typeof(LayoutMarks), new PropertyMetadata(false));

    public static bool GetData(DependencyObject element) => (bool)element.GetValue(DataProperty);

    public static void SetData(DependencyObject element, bool value) => element.SetValue(DataProperty, value);
}
