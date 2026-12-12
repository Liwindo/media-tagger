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
/// is often only a moment: a window opening, a short load).
/// </summary>
public sealed class SituationGuard(ISystemSignals signals, ModelNeed? need, Func<CancellationToken, Task<IReadOnlyList<string>>> otherModels)
{
    public static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan CheckEvery = TimeSpan.FromMinutes(1);

    public const int HoldAfter = 3;

    public const int ResumeAfter = 2;

    private IReadOnlyList<string> _models = [];

    /// <summary>Waits between readings (tests pass one that returns at once).</summary>
    public Func<TimeSpan, CancellationToken, Task> Delay { get; init; } = Task.Delay;

    /// <summary>A full check now, without the models of the run loaded.</summary>
    public Task<SituationReading> CheckAsync(CancellationToken ct) => CheckAsync(null, ct);

    /// <summary>
    /// A full check now; <paramref name="start"/>: with the run's models loaded, the reading from before they were (see
    /// <see cref="WatchAsync"/>).
    /// </summary>
    public async Task<SituationReading> CheckAsync(SystemSnapshot? start, CancellationToken ct)
    {
        _models = await otherModels(ct).ConfigureAwait(false);
        var s = await Task.Run(() => signals.Read(_models), ct).ConfigureAwait(false);
        return new(s, start is null ? Situation.Assess(s, need) : Situation.Assess(s, need, Situation.OtherShared(start), modelsLoaded: true));
    }

    /// <summary>
    /// Checks every <see cref="CheckEvery"/> until <see cref="ResumeAfter"/> checks in a row are good and returns the last
    /// one. Every check that keeps the run waiting goes to <paramref name="waiting"/>: its cause and what makes it go on,
    /// or that one more good check is due (without help). Ends with an <see cref="OperationCanceledException"/> when
    /// <paramref name="ct"/> is cancelled.
    /// </summary>
    public async Task<SituationReading> WaitAsync(Action<LocalText, LocalText?> waiting, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(waiting);
        var good = 0;
        while (true)
        {
            await Delay(CheckEvery, ct).ConfigureAwait(false);
            var r = await CheckAsync(ct).ConfigureAwait(false);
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
    /// While the models work: reads the counters every <see cref="WatchEvery"/> and returns the reading after
    /// <see cref="HoldAfter"/> bad ones in a row (the caller holds the run); runs until then or until <paramref name="ct"/>
    /// is cancelled. <paramref name="start"/> is the reading before the models were loaded: what other programs hold in
    /// shared memory beyond it is graphics data Windows moved out of the card for the models, so it counts as theirs.
    /// </summary>
    public async Task<SituationReading> WatchAsync(SystemSnapshot start, CancellationToken ct)
    {
        var shared = Situation.OtherShared(start);
        var bad = 0;
        while (true)
        {
            await Delay(WatchEvery, ct).ConfigureAwait(false);
            var s = await Task.Run(() => signals.Read(_models), ct).ConfigureAwait(false);
            var a = Situation.Assess(s, need, shared, modelsLoaded: true);
            bad = a.Go ? 0 : bad + 1;
            if (bad >= HoldAfter)
            {
                return new(s, a);
            }
        }
    }
}
