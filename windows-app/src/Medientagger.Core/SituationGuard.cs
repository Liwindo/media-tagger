using Medientagger.Core.Texts;

namespace Medientagger.Core;

/// <summary>
/// The start checks of the background, one a minute: after a bad one (or a run paused for the situation) a run starts
/// only after <see cref="SituationGuard.ResumeAfter"/> good ones in a row - as a run by hand waits.
/// </summary>
public sealed class SituationSettle
{
    private int _good = SituationGuard.ResumeAfter;

    /// <summary>A background run paused for the situation.</summary>
    public void Held() => _good = 0;

    /// <summary>Counts one check; true while it is good but not yet for long enough.</summary>
    public bool Settling(bool go)
    {
        _good = go ? Math.Min(_good + 1, SituationGuard.ResumeAfter) : 0;
        return go && _good < SituationGuard.ResumeAfter;
    }
}

/// <summary>One reading of the PC and the verdict on it.</summary>
public sealed record SituationReading(SystemSnapshot Snapshot, Assessment Verdict);

/// <summary>
/// The situation around one run (<see cref="Situation"/>). Before the run and while it waits, a full check (the other
/// models in Ollama included) every <see cref="CheckEvery"/>, until <see cref="ResumeAfter"/> checks in a row are good -
/// so that a program closed for a moment does not start the models only to hold them again. While the models work, the
/// counters every <see cref="WatchEvery"/>; the run holds after <see cref="HoldAfter"/> bad readings in a row (a single one
/// is often only a moment: a window opening, a short load), and changes between both models and one at a time
/// (<see cref="WatchAsync"/>).
/// </summary>
public sealed class SituationGuard(ISystemSignals signals, ModelNeed? need, Func<CancellationToken, Task<IReadOnlyList<string>>> otherModels)
{
    public static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    public const int HoldAfter = 3;

    public const int ResumeAfter = 2;

    /// <summary>
    /// Readings in a row with room for both models before a run that works with one at a time loads both again: as long
    /// as <see cref="ResumeAfter"/> checks <see cref="CheckEvery"/> apart.
    /// </summary>
    public static readonly int BackAfter = (int)(CheckEvery / WatchEvery) * (ResumeAfter - 1) + 1;

    private IReadOnlyList<string> _models = [];

    /// <summary>Waits between readings (tests pass one that returns at once).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>
    /// The working memory the run's models take once loaded: measured by the run's <see cref="ModelGate"/>, until then
    /// guessed (<see cref="ModelMemory.Guess"/>; the default models unless set).
    /// </summary>
    public Func<ModelMemory> Memory { get; set; } = () => ModelMemory.Of([OllamaSettings.Default.ProposeModel, OllamaSettings.Default.VerifyModel]);

    /// <summary>A full check now, without the models of the run loaded: working memory must have room for them too.</summary>
    public async Task<SituationReading> CheckAsync(CancellationToken ct)
    {
        var s = await ReadAsync(ct).ConfigureAwait(false);
        return new(s, Situation.Assess(s, need, memory: Memory()));
    }

    /// <summary>
    /// A full check now with the run's models loaded as <paramref name="loaded"/>; <paramref name="start"/>: the reading
    /// from before they were (see <see cref="WatchAsync"/>).
    /// </summary>
    public async Task<SituationReading> CheckAsync(SystemSnapshot start, ModelMode loaded, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(start);
        var s = await ReadAsync(ct).ConfigureAwait(false);
        return new(s, Situation.Assess(s, need, Situation.OtherShared(start), loaded));
    }

    private async Task<SystemSnapshot> ReadAsync(CancellationToken ct)
    {
        _models = await otherModels(ct).ConfigureAwait(false);
        return await Task.Run(() => signals.Read(_models), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks every <see cref="CheckEvery"/> until <see cref="ResumeAfter"/> checks in a row are good and returns the last
    /// one. Every check that keeps the run waiting goes to <paramref name="waiting"/>: its cause and what makes it go on,
    /// or that one more good check is due (without help). <paramref name="waiting"/> runs in the caller's context (the UI
    /// thread of a window shows it). Ends with an <see cref="OperationCanceledException"/> when <paramref name="ct"/> is
    /// cancelled.
    /// </summary>
    public async Task<SituationReading> WaitAsync(Action<LocalText, LocalText?> waiting, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        var good = 0;
        while (true)
        {
            // back in the caller's context after each pause and check: the reading itself runs on the pool (ReadAsync)
            await Delay(CheckEvery, ct).ConfigureAwait(true);
            var r = await CheckAsync(ct).ConfigureAwait(true);
            if (!r.Verdict.Go)
            {
                good = 0;
                waiting(r.Verdict.Text, r.Verdict.Help);
                continue;
            }
            if (++good >= ResumeAfter)
            {
                return r;
            }
            waiting(LocalText.Of(nameof(Strings.Situation_Settling)), null);
        }
    }

    /// <summary>
    /// While the models work as <paramref name="mode"/>: reads the counters every <see cref="WatchEvery"/> and returns a
    /// reading when the run has to change -
    /// <list type="bullet">
    /// <item>not even one model at a time fits for <see cref="HoldAfter"/> readings in a row: the last one (not
    /// <see cref="Assessment.Go"/>; the caller holds the run);</item>
    /// <item>with both models: both no longer fit for <see cref="HoldAfter"/> readings in a row, but one at a time did
    /// in some of them: the last of those (<see cref="ModelMode.OneAtATime"/>; the caller switches at once, without
    /// holding);</item>
    /// <item>one at a time: both fit for <see cref="BackAfter"/> readings in a row and working memory has room to load the
    /// other model: the last one (<see cref="ModelMode.Both"/>; the caller loads both again at the next file).</item>
    /// </list>
    /// Runs until then or until <paramref name="ct"/> is cancelled. <paramref name="start"/> is the reading before the
    /// models were loaded: what other programs hold in shared memory beyond it is graphics data Windows moved out of the
    /// card for the models, so it counts as theirs.
    /// </summary>
    public async Task<SituationReading> WatchAsync(SystemSnapshot start, ModelMode mode, CancellationToken ct)
    {
        var shared = Situation.OtherShared(start);
        var (bad, notBoth, both) = (0, 0, 0);
        SituationReading? oneFits = null;
        while (true)
        {
            await Delay(WatchEvery, ct).ConfigureAwait(false);
            var s = await Task.Run(() => signals.Read(_models), ct).ConfigureAwait(false);
            var r = new SituationReading(s, Situation.Assess(s, need, shared, mode));
            var (go, fitsBoth) = (r.Verdict.Go, r.Verdict.Go && r.Verdict.Mode == ModelMode.Both);
            bad = go ? 0 : bad + 1;
            if (bad >= HoldAfter)
            {
                return r;
            }
            if (mode == ModelMode.Both)
            {
                (notBoth, oneFits) = fitsBoth ? (0, null) : (notBoth + 1, go ? r : oneFits);
                if (notBoth >= HoldAfter && oneFits is not null)
                {
                    return oneFits;
                }
            }
            else
            {
                both = fitsBoth && Situation.RoomToLoad(s, Memory().One) ? both + 1 : 0;
                if (both >= BackAfter)
                {
                    return r;
                }
            }
        }
    }
}
