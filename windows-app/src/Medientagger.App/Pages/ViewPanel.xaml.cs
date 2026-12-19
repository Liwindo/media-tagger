using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// The view "Simple" / "All functions" (setup card "View" and step 1 of the setup assistant). A choice applies at once
/// and writes only the view; in "Simple" the hidden settings that differ from their default are named.
/// </summary>
public partial class ViewPanel : UserControl
{
    private AppSession? _session;
    private bool _loading;

    public ViewPanel() => InitializeComponent();

    public void Show(AppSession session)
    {
        _session = session;
        _loading = true;
        try
        {
            SimpleChoice.IsChecked = session.View == AppView.Simple;
            AllChoice.IsChecked = session.View == AppView.All;
            var deviations = session.View == AppView.Simple ? session.HiddenDeviations() : [];
            DeviationText.Text = deviations.Count == 0 ? "" : L10n.Format(Strings.View_Deviations, string.Join(", ", deviations.Select(SettingName)));
            DeviationBox.Visibility = deviations.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>The name of a hidden setting as its card or option calls it.</summary>
    internal static string SettingName(HiddenSetting setting) => setting switch
    {
        HiddenSetting.NewPhotosTiming => Strings.Hidden_NewPhotosTiming,
        HiddenSetting.OllamaHost => Strings.Hidden_OllamaHost,
        HiddenSetting.OwnModels => Strings.Hidden_OwnModels,
        HiddenSetting.OllamaBinding => Strings.Hidden_OllamaBinding,
        HiddenSetting.Strictness => Strings.Settings_Strictness,
        HiddenSetting.Areas => Strings.Hidden_Areas,
        HiddenSetting.NamesOnAllTypes => Strings.Settings_NamesOnAllTypes,
        HiddenSetting.Descriptions => Strings.Settings_Descriptions,
        HiddenSetting.OwnDescriptions => Strings.Settings_OwnDescriptions,
        HiddenSetting.ImageTexts => Strings.Settings_ImageTexts,
        HiddenSetting.ErrorLimit => Strings.Hidden_ErrorLimit,
        HiddenSetting.Files => Strings.Setup_Formats,
        _ => Strings.Setup_Places,
    };

    private void View_Checked(object sender, RoutedEventArgs e)
    {
        if (!_loading)
        {
            Choose(AllChoice.IsChecked == true ? AppView.All : AppView.Simple);
        }
    }

    private void ShowAll_Click(object sender, RoutedEventArgs e) => Choose(AppView.All);

    private void Choose(AppView view)
    {
        if (_session is null)
        {
            return;
        }
        Status.Visibility = Visibility.Collapsed;
        try
        {
            _session.SetView(view); // the window shows itself again, this panel included
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = Strings.Setup_NotSavedUntilExit;
            Status.Visibility = Visibility.Visible;
            _session.Log.Error("Setup", "View not saved", ex);
        }
        Show(_session);
    }
}
