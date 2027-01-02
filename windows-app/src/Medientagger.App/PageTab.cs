using System.Windows.Automation.Peers;
using System.Windows.Controls;

namespace Medientagger.App;

/// <summary>
/// A tab of a page (the settings page): a <see cref="RadioButton"/> of one group, so keyboard, selection and UI Automation
/// work as for the side bar, that screen readers announce as a tab. Style "PageTab" in Assets/Styles.xaml.
/// </summary>
public sealed class PageTab : RadioButton
{
    protected override AutomationPeer OnCreateAutomationPeer() => new PageTabPeer(this);

    private sealed class PageTabPeer(PageTab owner) : RadioButtonAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.TabItem;

        protected override string GetClassNameCore() => nameof(PageTab);
    }
}
