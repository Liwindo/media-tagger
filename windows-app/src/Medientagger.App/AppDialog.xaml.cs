using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>What a dialog is about: decides its icon and colour.</summary>
public enum DialogTone
{
    Info,
    Question,
    Warning,
    Error,
}

/// <summary>A page a dialog offers to read before deciding: the button's label and the https address.</summary>
public sealed record DialogLink(string Text, Uri Target);

/// <summary>The button the user chose; <see cref="Close"/> also when the window is closed with its X or Esc.</summary>
public enum DialogChoice
{
    Primary,
    Secondary,
    Close,
}

/// <summary>
/// The app's own message and question dialog instead of <see cref="MessageBox"/>. Its buttons are in the
/// app's language and say what they do ("Upload", "Cancel" instead of "Yes", "No"); the window title is the dialog's
/// title (UI tests find it by name), and the buttons have the automation ids DialogPrimary, DialogSecondary and
/// DialogClose. Questions that change something keep the safe choice as the default button (Enter), like the
/// message boxes before (default "No").
/// </summary>
public sealed partial class AppDialog : Window
{
    private DialogChoice _choice = DialogChoice.Close;
    private readonly DialogLink? _link;

    internal AppDialog(DialogTone tone, string title, string message, string primary, string? secondary, string? close, DialogChoice defaultChoice,
        DialogLink? link = null)
    {
        InitializeComponent();
        DarkTitleBar.Attach(this);
        Title = title;
        Heading.Text = title;
        Message.Text = message;
        Message.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        _link = link;
        LinkButton.Content = link?.Text;
        LinkButton.Visibility = link is null ? Visibility.Collapsed : Visibility.Visible;
        PrimaryButton.Content = primary;
        Set(SecondaryButton, secondary);
        Set(CloseButton, close);
        var defaultButton = defaultChoice switch
        {
            DialogChoice.Secondary when secondary is not null => SecondaryButton,
            DialogChoice.Close when close is not null => CloseButton,
            _ => PrimaryButton,
        };
        defaultButton.IsDefault = true;
        // Esc = the close button; a dialog with only one button closes with it as well
        EscapeChoice = close is not null ? DialogChoice.Close : secondary is null ? DialogChoice.Primary : null;
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape && EscapeChoice is { } choice)
            {
                e.Handled = true;
                Choose(choice);
            }
        };
        Loaded += (_, _) => defaultButton.Focus();

        ToneIcon.Data = (Geometry)FindResource(tone switch
        {
            DialogTone.Warning => "IconWarning",
            DialogTone.Error => "IconError",
            DialogTone.Question => "IconQuestion",
            _ => "IconInfo",
        });
        ToneIcon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, tone switch
        {
            DialogTone.Warning => "SystemFillColorCautionBrush",
            DialogTone.Error => "SystemFillColorCriticalBrush",
            _ => "AccentTextFillColorPrimaryBrush",
        });
    }

    /// <summary>The chosen button after <see cref="Window.ShowDialog"/>.</summary>
    internal DialogChoice Choice => _choice;

    /// <summary>What Esc chooses (null: Esc does nothing - two buttons without a close button).</summary>
    internal DialogChoice? EscapeChoice { get; }

    /// <summary>The button that Enter presses.</summary>
    internal Button DefaultButton => PrimaryButton.IsDefault ? PrimaryButton : SecondaryButton.IsDefault ? SecondaryButton : CloseButton;

    /// <summary>
    /// Test bench only (Medientagger.App.Tests): answers the dialogs shown on this thread instead of showing them - called
    /// with the title and the message. Per thread, so tests running side by side do not answer each other's dialogs.
    /// </summary>
    [ThreadStatic]
    internal static Func<string, string, DialogChoice>? TestAnswer;

    /// <summary>Test bench only: the link of the last dialog answered by <see cref="TestAnswer"/> (null: it had none).</summary>
    [ThreadStatic]
    internal static DialogLink? TestLastLink;

    /// <summary>
    /// Shows the dialog over <paramref name="owner"/> (or the main window) and waits for the answer;
    /// <paramref name="link"/> = an optional page to read before deciding, opened in the browser (the dialog stays open).
    /// </summary>
    public static DialogChoice Show(Window? owner, DialogTone tone, string title, string message, string primary,
        string? secondary = null, string? close = null, DialogChoice defaultChoice = DialogChoice.Primary, DialogLink? link = null)
    {
        if (TestAnswer is { } answer)
        {
            TestLastLink = link;
            return answer(title, message);
        }
        var dialog = new AppDialog(tone, title, message, primary, secondary, close, defaultChoice, link);
        owner ??= Application.Current?.MainWindow is { IsVisible: true } main ? main : null;
        if (owner is not null && owner != dialog)
        {
            dialog.Owner = owner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        dialog.ShowDialog();
        return dialog.Choice;
    }

    /// <summary>A question whose answer changes something: <paramref name="confirm"/> or Cancel (the default).</summary>
    public static bool Confirm(Window? owner, DialogTone tone, string title, string message, string confirm, DialogLink? link = null) =>
        Show(owner, tone, title, message, confirm, close: Strings.Common_Cancel, defaultChoice: DialogChoice.Close, link: link) == DialogChoice.Primary;

    /// <summary>Opens the link in the browser; when Windows cannot start it, the dialog shows the address instead.</summary>
    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (_link is { } link && !Pages.SetupPage.OpenReleasePage(link.Target, null, "Dialog"))
        {
            LinkFailed.Text = L10n.Format(Strings.Setup_WhatsNewFailed, link.Target.AbsoluteUri);
            LinkFailed.Visibility = Visibility.Visible;
        }
    }

    /// <summary>A message with an OK button.</summary>
    public static void Inform(Window? owner, DialogTone tone, string title, string message) =>
        Show(owner, tone, title, message, Strings.Common_Ok);

    /// <summary>
    /// Test bench only: answers the text questions (<see cref="AskText"/>) shown on this thread - called with the title and
    /// the message, returns the text entered or null for Cancel.
    /// </summary>
    [ThreadStatic]
    internal static Func<string, string, string?>? TestText;

    /// <summary>
    /// Asks for a name (<paramref name="label"/> above the field, <paramref name="initial"/> in it): the trimmed text, or
    /// null for Cancel. <paramref name="confirm"/> works once the field holds more than spaces; Enter presses it.
    /// </summary>
    public static string? AskText(Window? owner, string title, string message, string label, string initial, string confirm)
    {
        if (TestText is { } answer)
        {
            return answer(title, message)?.Trim();
        }
        var dialog = new AppDialog(DialogTone.Question, title, message, confirm, null, Strings.Common_Cancel, DialogChoice.Primary);
        dialog.InputLabel.Text = label;
        AutomationProperties.SetName(dialog.Input, label);
        dialog.Input.Text = initial;
        dialog.InputPanel.Visibility = Visibility.Visible;
        dialog.Input.SelectAll();
        dialog.PrimaryButton.IsEnabled = initial.Trim().Length > 0;
        dialog.Loaded += (_, _) => dialog.Input.Focus();
        owner ??= Application.Current?.MainWindow is { IsVisible: true } main ? main : null;
        if (owner is not null)
        {
            dialog.Owner = owner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
        dialog.ShowDialog();
        return dialog.Choice == DialogChoice.Primary ? dialog.Input.Text.Trim() : null;
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e) => PrimaryButton.IsEnabled = Input.Text.Trim().Length > 0;

    private static void Set(Button button, string? label)
    {
        button.Content = label;
        button.Visibility = label is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Choice_Click(object sender, RoutedEventArgs e) =>
        Choose(sender == PrimaryButton ? DialogChoice.Primary : sender == SecondaryButton ? DialogChoice.Secondary : DialogChoice.Close);

    private void Choose(DialogChoice choice)
    {
        _choice = choice;
        Close();
    }
}
