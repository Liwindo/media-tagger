using System.Windows;

namespace Medientagger.App;

/// <summary>
/// The spacing roles of Assets/Styles.xaml for elements created in code: the element takes its Margin from the role's
/// resource, so code sets no numbers of its own and a changed value in the styles reaches it too.
/// </summary>
public static class Spacing
{
    public const string Under = "SpaceUnder";
    public const string Option = "SpaceOption";
    public const string Row = "SpaceRow";
    public const string Content = "SpaceContent";
    public const string Paragraph = "SpaceParagraph";
    public const string FormRow = "SpaceFormRow";
    public const string Block = "SpaceBlock";
    public const string Section = "SpaceSection";
    public const string Entry = "SpaceEntry";
    public const string Card = "SpaceCard";
    public const string Inline = "SpaceInline";
    public const string Aside = "SpaceAside";
    public const string Icon = "SpaceIcon";
    public const string IconCentered = "SpaceIconCentered";
    public const string Column = "SpaceColumn";
    public const string AsideCaption = "SpaceAsideCaption";
    public const string ColumnCaption = "SpaceColumnCaption";
    public const string IndentOption = "IndentOption";
    public const string Button = "SpaceButton";
    public const string Chip = "SpaceChip";
    public const string FlowItem = "SpaceFlowItem";

    /// <summary>Gives <paramref name="element"/> the Margin of <paramref name="role"/> (one of the constants above).</summary>
    public static T Apply<T>(T element, string role) where T : FrameworkElement
    {
        element.SetResourceReference(FrameworkElement.MarginProperty, role);
        return element;
    }

    /// <summary>The first item of a list sits right at its container; every later one gets the gap of <paramref name="role"/>.</summary>
    public static T ApplyInList<T>(T element, int index, string role) where T : FrameworkElement =>
        index == 0 ? element : Apply(element, role);
}
