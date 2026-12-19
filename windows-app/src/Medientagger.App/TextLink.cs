using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;

namespace Medientagger.App;

/// <summary>
/// A text that names a place of the program ("Setup → Analysis", the page "Approvals") with a link to it right after
/// the text, so the reference leads there also when the view hides that place.
/// </summary>
public static class TextLink
{
    /// <summary>
    /// Shows <paramref name="text"/> in <paramref name="block"/>; with <paramref name="link"/> and
    /// <paramref name="target"/> a link follows that opens the target (a navigation target, e.g. "setup#analysis").
    /// </summary>
    public static void Show(TextBlock block, string text, string? link, string? target, Action<string>? navigate, string automationId)
    {
        ArgumentNullException.ThrowIfNull(block);
        block.Inlines.Clear();
        block.Inlines.Add(new Run(text));
        if (link is null || target is null || navigate is null)
        {
            return;
        }
        var hyperlink = new Hyperlink(new Run(link));
        hyperlink.Click += (_, _) => navigate(target);
        AutomationProperties.SetAutomationId(hyperlink, automationId);
        block.Inlines.Add(new Run(text.Length > 0 ? " " : ""));
        block.Inlines.Add(hyperlink);
    }
}
