using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// The card "About" of the setup page: the program's license
/// (AGPL-3.0-or-later), a button that opens the license folder next to the program (license, third-party notices, notices
/// of Ollama and the AI models), and - only once the program has a donation page - a sentence with a button that opens it.
/// Both buttons start their program through <see cref="SetupPage.StartProcess"/> (explorer.exe with its full path;
/// the donation page as a fixed https address).
/// </summary>
public partial class AboutCard : UserControl
{
    private AppSession? _session;
    private Uri? _sponsor;

    public AboutCard() => InitializeComponent();

    /// <summary>The license folder in the program folder (copied there by the build, Licenses\*.txt).</summary>
    internal static string DefaultLicensesDir => Path.Combine(AppContext.BaseDirectory, "Licenses");

    /// <summary>Where "Open license folder" leads; tests point it at a missing folder.</summary>
    internal string LicensesDir { get; set; } = DefaultLicensesDir;

    /// <summary>Fills the card; <paramref name="sponsor"/> is the donation page (null: none yet, the part stays hidden).</summary>
    public void Show(AppSession session, Uri? sponsor)
    {
        _session = session;
        _sponsor = sponsor is { Scheme: "https" } ? sponsor : null;
        SupportPanel.Visibility = _sponsor is null ? Visibility.Collapsed : Visibility.Visible;
        Spacing.Apply(LicenseText, _sponsor is null ? "SpaceContent" : "SpaceBlock"); // under the title, or under the donation part
        StatusBox.Show(AboutBox, AboutStatus, "");
    }

    private void Licenses_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(LicensesDir))
        {
            StatusBox.Show(AboutBox, AboutStatus, Strings.About_LicensesMissing);
            _session?.Log.Warn("Settings", "License folder missing: " + LicensesDir);
            return;
        }
        var psi = new ProcessStartInfo(WindowsPrograms.Explorer) { UseShellExecute = false }; // full path
        psi.ArgumentList.Add(LicensesDir);
        Start(psi, "License folder", Strings.About_LicensesFailed);
    }

    private void Support_Click(object sender, RoutedEventArgs e)
    {
        if (_sponsor is null)
        {
            return; // the button is hidden then
        }
        StatusBox.Show(AboutBox, AboutStatus, OpenDonationPage(_sponsor, _session?.Log, "Settings") ? "" : FailedText(_sponsor));
    }

    /// <summary>
    /// Opens the donation page in the browser (a fixed https address; card "About", the overview's thanks and the sidebar
    /// entry "Support"). False when
    /// Windows could not start the browser - the caller then shows <see cref="FailedText"/> with the address to open by
    /// hand, so a donation never fails at the program.
    /// </summary>
    internal static bool OpenDonationPage(Uri page, AppLog? log, string area)
    {
        ArgumentNullException.ThrowIfNull(page);
        try
        {
            SetupPage.StartProcess(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true })?.Dispose();
            log?.Info(area, "Donation page opened");
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            if (log is not null)
            {
                log.Warn(area, "Donation page not opened: " + ex.Message); // the log only; the window shows FailedText
            }
            return false;
        }
    }

    /// <summary>The message when the browser did not open: with the address, to open it by hand.</summary>
    internal static string FailedText(Uri page) => L10n.Format(Strings.About_SupportFailed, page.AbsoluteUri);

    /// <summary>The browser did not open from elsewhere (the sidebar entry "Support"): the card shows the address.</summary>
    internal void ShowSupportFailed(Uri page) => StatusBox.Show(AboutBox, AboutStatus, FailedText(page));

    private void Start(ProcessStartInfo psi, string what, string failed)
    {
        try
        {
            SetupPage.StartProcess(psi)?.Dispose();
            StatusBox.Show(AboutBox, AboutStatus, "");
            _session?.Log.Info("Settings", what + " opened");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            StatusBox.Show(AboutBox, AboutStatus, failed);
            _session?.Log.Warn("Settings", $"{what} not opened: {ex.Message}");
        }
    }
}
