using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App;

/// <summary>How the progress at the top of the side bar looks: lit while a run works, calm while it waits, green when done.</summary>
public enum ProgressTone
{
    Active,
    Calm,
    Done,
}

/// <summary>What the progress at the top of the side bar shows (<see cref="SidebarProgress.Describe"/>).</summary>
public sealed record ProgressView(bool Visible, string State, string Title, string Percent, double Fraction, bool Bar, string Sub, bool Running, ProgressTone Tone)
{
    public static readonly ProgressView Hidden = new(false, "", "", "", 0, false, "", false, ProgressTone.Calm);
}

/// <summary>
/// The progress of the analysis at the top of the side bar, on every page once the full run may start: a run with its
/// share and the time left, otherwise the full run paused, ready to start or done. A click opens the page "Analyse".
/// </summary>
public partial class SidebarProgress : UserControl
{
    private AppSession? _session;
    private Action<string>? _navigate;
    private Storyboard? _shine;

    public SidebarProgress()
    {
        InitializeComponent();
    }

    /// <summary>What the box shows now.</summary>
    internal ProgressView View { get; private set; } = ProgressView.Hidden;

    public void Attach(AppSession session, Action<string> navigate)
    {
        _session = session;
        _navigate = navigate;
        var runs = session.Runs;
        runs.Started += OnStarted;
        runs.Status += OnStatus;
        runs.Progress += OnProgress;
        runs.Finished += OnFinished;
        runs.FullChanged += Show;
        Show();
    }

    public void Detach()
    {
        if (_session is not { } session)
        {
            return;
        }
        var runs = session.Runs;
        runs.Started -= OnStarted;
        runs.Status -= OnStatus;
        runs.Progress -= OnProgress;
        runs.Finished -= OnFinished;
        runs.FullChanged -= Show;
        StopShine();
    }

    private void OnStarted(RunKind kind) => Show();

    private void OnStatus(string text) => Show();

    private void OnProgress(AnalysisProgress p) => Show();

    private void OnFinished(RunOutcome outcome) => Show();

    private void Card_Click(object sender, RoutedEventArgs e) => _navigate?.Invoke("analysis");

    internal void Show()
    {
        if (_session is not { } session)
        {
            return;
        }
        var runs = session.Runs;
        View = Describe(runs.Kind, runs.Last, runs.Full, runs.OpenAtStart, runs.IsPausing, runs.Waiting, session.Settings);
        Visibility = View.Visible ? Visibility.Visible : Visibility.Collapsed;
        if (!View.Visible)
        {
            StopShine();
            return;
        }
        StateText.Text = View.State.ToUpper(CultureInfo.CurrentUICulture);
        AutomationProperties.SetName(StateText, View.State);
        TitleText.Text = View.Title;
        PercentText.Text = View.Percent;
        Bar.Visibility = View.Bar ? Visibility.Visible : Visibility.Collapsed;
        Bar.Value = View.Fraction;
        SubText.Text = View.Sub;
        Card.Tag = View.Running ? "running" : null;
        Dot.SetResourceReference(Shape.FillProperty, View.Tone switch
        {
            ProgressTone.Active => "AccentFillColorDefaultBrush",
            ProgressTone.Done => "SystemFillColorSuccessBrush",
            _ => "TextFillColorTertiaryBrush",
        });
        AutomationProperties.SetHelpText(Card, string.Join(" · ", new[] { View.State, View.Title, View.Percent, View.Sub }.Where(s => s.Length > 0)));
        if (View.Running && View.Bar)
        {
            StartShine();
        }
        else
        {
            StopShine();
        }
    }

    /// <summary>
    /// The box for the run going (<paramref name="kind"/>, its latest progress <paramref name="last"/>) or, without a run,
    /// for the full run as last read (<paramref name="full"/>). Shown only once the full run may start - a run of the full
    /// kind may: its start checked it. <paramref name="openAtStart"/>: open files of the full run when the run began (its
    /// share counts from there).
    /// </summary>
    internal static ProgressView Describe(RunKind? kind, AnalysisProgress? last, FullRunState? full, int? openAtStart, bool pausing,
        LocalText? waiting, LocalSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (kind is { } k)
        {
            if (k == RunKind.Trial && full?.Possible != true)
            {
                return ProgressView.Hidden; // the first trial run: the full run cannot start yet
            }
            var (done, total) = RunController.ShareOf(k, last, full, openAtStart);
            var fraction = total == 0 ? 0 : (double)done / total;
            var title = k switch
            {
                RunKind.Trial => Strings.Analysis_TrialTitle,
                RunKind.Descriptions => Strings.Side_Descriptions,
                _ => Strings.Analysis_FullTitle,
            };
            var state = pausing ? Strings.RunState_Pausing : waiting is not null ? Strings.RunState_Waiting : Strings.RunState_Running;
            var sub = waiting is { } why ? why.Ui
                : last is { Done: > 0 } q && q.Done < q.Total
                    ? L10n.Format(Strings.Side_Left, RunEstimate.Text(TimeSpan.FromTicks(q.Elapsed.Ticks / q.Done * (q.Total - q.Done))))
                    : Strings.Analysis_Starting;
            return new ProgressView(true, state, title, Percent(fraction), fraction, true, sub, !pausing && waiting is null, ProgressTone.Active);
        }
        if (full is not { Possible: true } s)
        {
            return ProgressView.Hidden;
        }
        if (s.Open == 0)
        {
            var files = L10n.Format(settings.Mode == NewPhotosMode.Manual ? Strings.Side_Files : Strings.Side_FilesAuto, s.Total);
            return new ProgressView(true, Strings.RunState_Done, Strings.Side_AllDone, "", 1, false, files, false, ProgressTone.Done);
        }
        var share = s.Total == 0 ? 0 : (double)(s.Total - s.Open) / s.Total;
        if (!settings.FullRunStarted)
        {
            return new ProgressView(true, Strings.RunState_Ready, Strings.Analysis_FullTitle, Percent(share), share, true,
                L10n.Format(Strings.Side_OpenCanStart, s.Open), false, ProgressTone.Calm);
        }
        var next = settings.Mode switch
        {
            NewPhotosMode.Idle => L10n.Format(Strings.Side_OpenIdle, s.Open),
            NewPhotosMode.Time => L10n.Format(Strings.Side_OpenAt, s.Open, BackgroundPolicy.Clock(settings.At)),
            _ => L10n.Format(Strings.Side_Open, s.Open),
        };
        return new ProgressView(true, Strings.RunState_Paused, Strings.Analysis_FullTitle, Percent(share), share, true, next, false, ProgressTone.Calm);
    }

    /// <summary>Whole percent, never rounded up to 100 before the end.</summary>
    private static string Percent(double fraction) => (Math.Floor(fraction * 100) / 100).ToString("P0", CultureInfo.CurrentCulture);

    /// <summary>The shine over the bar: only while Windows shows animations (<see cref="Motion.Allowed"/>).</summary>
    private void StartShine()
    {
        if (_shine is not null || !Motion.Allowed || TryFindResource("ShineColor") is not Color color)
        {
            return;
        }
        Bar.ApplyTemplate();
        if (Bar.Template.FindName("Shine", Bar) is not Rectangle shine)
        {
            return;
        }
        var move = new TranslateTransform(-1, 0);
        shine.Fill = new LinearGradientBrush(
            [new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 0), new GradientStop(color, 0.5), new GradientStop(Color.FromArgb(0, color.R, color.G, color.B), 1)],
            new Point(0, 0), new Point(1, 0)) { RelativeTransform = move };
        var run = new DoubleAnimation(-1, 1, new Duration(TimeSpan.FromSeconds(1.8))) { RepeatBehavior = RepeatBehavior.Forever };
        Storyboard.SetTarget(run, shine);
        Storyboard.SetTargetProperty(run, new PropertyPath("Fill.RelativeTransform.X"));
        _shine = new Storyboard { Children = { run } };
        _shine.Begin(shine, true);
    }

    private void StopShine()
    {
        if (_shine is null)
        {
            return;
        }
        if (Bar.Template?.FindName("Shine", Bar) is Rectangle shine)
        {
            _shine.Stop(shine);
            shine.Fill = null;
        }
        _shine = null;
    }
}
