using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// What <see cref="SentencePanel"/> shows of a file's sentence. <paramref name="Own"/>: the user's own sentence (not
/// markable, "Beschreibung der KI verwenden" next to "Bearbeiten"); <paramref name="Markable"/>: the sentence of the models
/// as a card to mark wrong (<paramref name="Wrong"/>), otherwise only to read; <paramref name="Editable"/>: "Bearbeiten";
/// <paramref name="Waiting"/>: an own sentence not in Nextcloud yet, <paramref name="NeedsServerApp"/>: because the server
/// app is older than 1.0.0.
/// </summary>
public sealed record SentenceView(string Text, bool Own, bool Markable, bool Wrong, bool Editable, bool Waiting = false, bool NeedsServerApp = false);

/// <summary>
/// The sentence of a file in the review view and on the page "Dateien": the sentence of the models to mark wrong (click
/// or the key 0 of the review view), the user's own sentence, editing with Enter (apply) and Esc (cancel). The page does
/// the saving: <see cref="WrongChanged"/>, <see cref="Saving"/> (the text already cleaned, never empty) and
/// <see cref="UsingModel"/>; afterwards it shows the stored state with <see cref="Show"/>.
/// </summary>
public partial class SentencePanel : UserControl
{
    private SentenceView? _view;

    public SentencePanel() => InitializeComponent();

    /// <summary>The sentence of the models was marked wrong (true) or right again.</summary>
    public event Func<bool, Task>? WrongChanged;

    /// <summary>The user applied an own sentence (cleaned, not empty).</summary>
    public event Func<string, Task>? Saving;

    /// <summary>"Beschreibung der KI verwenden": the own sentence goes.</summary>
    public event Func<Task>? UsingModel;

    /// <summary>
    /// The card of the models' sentence shows the key 0 of the review view (true) or no key, with the tool tip of the page
    /// (<see cref="ChipTip"/>).
    /// </summary>
    public bool ShowsKey { get; set; } = true;

    /// <summary>What a click on the card does, as its tool tip and help text.</summary>
    public string ChipTip { get; set; } = Strings.Review_SentenceTip;

    /// <summary>The text box is open: keys belong to it.</summary>
    public bool IsEditing => EditArea.Visibility == Visibility.Visible;

    /// <summary>The card to mark (null: no sentence of the models shown to mark).</summary>
    internal ToggleButton? Chip => ChipHost.Content as ToggleButton;

    /// <summary>
    /// Shows <paramref name="view"/> (null: no sentence - the panel collapses) with <paramref name="info"/> under it (what
    /// the last action did); an open text box closes.
    /// </summary>
    public void Show(SentenceView? view, string? info = null)
    {
        _view = view;
        InfoText.Text = info ?? "";
        InfoText.Visibility = info is null ? Visibility.Collapsed : Visibility.Visible;
        EditArea.Visibility = Visibility.Collapsed;
        ChipHost.Content = null;
        Visibility = view is null ? Visibility.Collapsed : Visibility.Visible;
        if (view is null)
        {
            return;
        }
        if (view.Markable && !view.Own)
        {
            var chip = new ToggleButton
            {
                Content = view.Text,
                Tag = ShowsKey ? "0" : null,
                IsChecked = view.Wrong,
                Style = (Style)FindResource("SentenceChip"),
                ToolTip = ChipTip,
            };
            AutomationProperties.SetHelpText(chip, ChipTip);
            // a button with text content drops "_" from its automation name as an access key marker, also from a name set
            // here; doubled, the screen reader gets the text as it is
            AutomationProperties.SetName(chip, view.Text.Replace("_", "__", StringComparison.Ordinal));
            AutomationProperties.SetAutomationId(chip, "SentenceChip");
            chip.Checked += async (_, _) => await RaiseWrongAsync(true);
            chip.Unchecked += async (_, _) => await RaiseWrongAsync(false);
            ChipHost.Content = chip;
            TextCard.Visibility = Visibility.Collapsed;
        }
        else
        {
            TextLabel.Text = view.Own ? Strings.Sentence_OwnLabel : Strings.Review_SentenceLabel;
            PlainText.Text = view.Text;
            StateText.Text = view.NeedsServerApp ? Strings.Sentence_WaitingServerApp : Strings.Sentence_Waiting;
            StateText.Visibility = view.Own && view.Waiting ? Visibility.Visible : Visibility.Collapsed;
            TextCard.Visibility = Visibility.Visible;
        }
        UseModelButton.Visibility = view.Own ? Visibility.Visible : Visibility.Collapsed;
        Actions.Visibility = view.Editable ? Visibility.Visible : Visibility.Collapsed;
        ChipHost.Visibility = Visibility.Visible;
    }

    /// <summary>The key 0 of the review view: marks the sentence of the models wrong or right again.</summary>
    public void ToggleWrong()
    {
        if (Chip is { IsEnabled: true } chip && !IsEditing)
        {
            chip.IsChecked = chip.IsChecked != true;
        }
    }

    private Task RaiseWrongAsync(bool wrong) => WrongChanged?.Invoke(wrong) ?? Task.CompletedTask;

    /// <summary>Opens the text box with the sentence shown (own or the models').</summary>
    internal void Edit()
    {
        if (_view is not { Editable: true } view)
        {
            return;
        }
        EditBox.MaxLength = OwnDescription.MaxLength;
        EditBox.Text = view.Text;
        ChipHost.Visibility = Visibility.Collapsed;
        TextCard.Visibility = Visibility.Collapsed;
        Actions.Visibility = Visibility.Collapsed;
        EditArea.Visibility = Visibility.Visible;
        UpdateApply();
        EditBox.Focus();
        EditBox.SelectAll();
    }

    private void Edit_Click(object sender, RoutedEventArgs e) => Edit();

    private async void UseModel_Click(object sender, RoutedEventArgs e)
    {
        if (UsingModel is { } handler)
        {
            await handler();
        }
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Show(_view);

    /// <summary>The line under the panel (what the last action did), for a test.</summary>
    internal string Info => InfoText.Visibility == Visibility.Visible ? InfoText.Text : "";

    private async void Apply_Click(object sender, RoutedEventArgs e) => await ApplyAsync();

    private async void EditBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await ApplyAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Show(_view);
        }
    }

    private void EditBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateApply();

    /// <summary>Nothing left after cleaning cannot be applied - a sentence goes by marking it wrong.</summary>
    private void UpdateApply() => ApplyButton.IsEnabled = OwnDescription.Clean(EditBox.Text).Length > 0;

    /// <summary>Applies the text: the same own sentence again closes the box; otherwise the page saves it.</summary>
    internal async Task ApplyAsync()
    {
        var text = OwnDescription.Clean(EditBox.Text);
        if (text.Length == 0 || _view is null)
        {
            return;
        }
        if (_view.Own && text == _view.Text)
        {
            Show(_view);
            return;
        }
        if (Saving is { } handler)
        {
            await handler(text);
        }
    }
}
