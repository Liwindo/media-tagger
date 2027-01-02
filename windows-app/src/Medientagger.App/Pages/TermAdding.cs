using System.Windows;
using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// Changing the terms of the term list, shared by the page "Term list" (its field, "Move …") and the page of suggestions
/// (the ticked words and names): counts the files the change would analyse again and, with any, asks with their number
/// and the time they take - a change of kind always asks; then writes it while runs are kept away and queues those
/// files. The page shows the result and loads again.
/// </summary>
internal static class TermAdding
{
    /// <summary>What came of it: <paramref name="Refused"/> is the line to show when nothing was written (a run, an invalid or
    /// known term, an error); otherwise <paramref name="Added"/> files were queued.</summary>
    internal sealed record Outcome(string? Refused, int Added);

    /// <summary>Adds <paramref name="term"/> (trimmed) to <paramref name="place"/>; null when the question was cancelled.</summary>
    internal static Task<Outcome?> AddAsync(AppSession session, Window? owner, string term, TermPlace place) =>
        AddAsync(session, owner, [(term, place)]);

    /// <summary>
    /// Adds all of <paramref name="items"/> in one change of the file with one question; null when it was cancelled.
    /// Refused as a whole if one of them cannot be added.
    /// </summary>
    internal static async Task<Outcome?> AddAsync(AppSession session, Window? owner, IReadOnlyList<(string Term, TermPlace Place)> items)
    {
        var names = items.Select(i => i.Term.Trim()).ToList();
        var title = names.Count == 1
            ? L10n.Format(Strings.Terms_AddQuestionTitle, names[0])
            : L10n.Format(Strings.Terms_AddManyTitle, L10n.Plural(names.Count, Strings.Terms_TermCount_One, Strings.Terms_TermCount_Other));
        return await ChangeAsync(session, owner, title, Strings.Terms_Add, askAlways: null,
            ctx => ctx.VocabularyWithAdded(items), // refuses an invalid or known term
            ctx => VocabularyFile.Add(ctx.VocabularyFile, items),
            added => $"Added: {string.Join(", ", items.Select(i => $"{i.Term.Trim()} ({Describe(i.Place)})"))} - {added} files to analyse again");
    }

    /// <summary>
    /// Moves <paramref name="term"/> to <paramref name="to"/>: another group changes no analysis and asks nothing; another
    /// kind asks first (with the files it analyses again, if any). Null when the question was cancelled.
    /// </summary>
    internal static Task<Outcome?> MoveAsync(AppSession session, Window? owner, string term, TermPlace from, TermPlace to)
    {
        if (session.Context is not { } ctx)
        {
            return Task.FromResult<Outcome?>(new(Strings.Common_NoConfig, 0));
        }
        var file = ctx.LoadVocabularyFile();
        var kind = TermKinds.Kind(to, file);
        var kindChanged = TermKinds.Kind(from, file).Name != kind.Name;
        return ChangeAsync(session, owner, L10n.Format(Strings.Terms_KindQuestionTitle, term, kind.Name), Strings.Terms_KindChange,
            askAlways: kindChanged ? L10n.Format(Strings.Terms_KindQuestionNone, term, kind.Name) : null,
            c => c.VocabularyWithMoved(term, to),
            c => VocabularyFile.Move(c.VocabularyFile, term, to),
            added => $"Moved: {term} ({Describe(from)} -> {Describe(to)}) - {added} files to analyse again");
    }

    /// <summary>
    /// The shared course of a change: count (<paramref name="after"/>: the term list in effect after it), ask if files
    /// would be analysed again - or always, with <paramref name="askAlways"/> as the text when none would -, write
    /// (<paramref name="write"/>) while runs are kept away, queue.
    /// </summary>
    private static async Task<Outcome?> ChangeAsync(AppSession session, Window? owner, string title, string confirm, string? askAlways,
        Func<AppContextInfo, Vocabulary> after, Action<AppContextInfo> write, Func<int, string> logLine)
    {
        if (session.Context is not { } ctx)
        {
            return new(Strings.Common_NoConfig, 0);
        }
        if (session.RunActive)
        {
            return new(session.Runs.BusyText, 0); // a run, or what else holds the term list
        }
        var log = session.Log;
        try
        {
            var (again, time) = await Task.Run(() =>
            {
                var then = ctx.CreatePipeline(after(ctx));
                using var c = Catalog.Open(MedientaggerPaths.Database);
                var now = ctx.CreatePipeline();
                VocabularyChanges.Apply(c, now.Vocabulary, now.Version, DateTimeOffset.UtcNow, log); // only this change counts below
                var n = VocabularyChanges.Preview(c, then.Vocabulary, then.Version);
                return (n, RunEstimate.Remaining(n, c.AnalysisTime().AverageMs));
            });
            if (again > 0 || askAlways is not null)
            {
                var files = L10n.Plural(again, Strings.Common_Files_One, Strings.Common_Files_Other);
                var question = again == 0 ? askAlways!
                    : time is { } t ? L10n.Format(Strings.Terms_AddQuestion, files, RunEstimate.Text(t)) : L10n.Format(Strings.Terms_AddQuestionNoTime, files);
                if (!AppDialog.Confirm(owner, DialogTone.Question, title, question, confirm))
                {
                    return null;
                }
            }
            int added;
            // taken after the question - the background may have started a run while it was open
            using (var reservation = session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Vocabulary))))
            {
                if (reservation is null)
                {
                    return new(session.Runs.BusyText, 0);
                }
                write(ctx);
                added = await Task.Run(() =>
                {
                    var pipe = ctx.CreatePipeline();
                    using var c = Catalog.Open(MedientaggerPaths.Database);
                    var before = c.PendingReanalysis();
                    return Math.Max(0, VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log).Queued - before);
                });
            }
            log.Info("Terms", logLine(added));
            return new(null, added);
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                                       or System.Text.Json.JsonException)
        {
            log.Warn("Terms", $"Changing the term list failed: {ex.Message}");
            return new(ErrorText.Line(ex, Strings.Common_NotSaved), 0);
        }
    }

    /// <summary>
    /// A change of the groups (new, renamed, removed) while runs are kept away: it changes no analysis, the stored state
    /// of the term list follows it. The line to show when it was refused, or null.
    /// </summary>
    internal static async Task<string?> ChangeGroupsAsync(AppSession session, Action<string> write, string logLine)
    {
        if (session.Context is not { } ctx)
        {
            return Strings.Common_NoConfig;
        }
        if (session.RunActive)
        {
            return session.Runs.BusyText;
        }
        var log = session.Log;
        try
        {
            using var reservation = session.Runs.TryReserve(LocalText.Of(nameof(Strings.Reserve_Vocabulary)));
            if (reservation is null)
            {
                return session.Runs.BusyText;
            }
            write(ctx.VocabularyFile);
            await Task.Run(() =>
            {
                var pipe = ctx.CreatePipeline();
                using var c = Catalog.Open(MedientaggerPaths.Database);
                VocabularyChanges.Apply(c, pipe.Vocabulary, pipe.Version, DateTimeOffset.UtcNow, log);
            });
            log.Info("Terms", logLine);
            return null;
        }
        catch (Exception ex) when (ex is ConfigException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException
                                       or System.Text.Json.JsonException)
        {
            log.Warn("Terms", $"Changing the groups failed: {ex.Message}");
            return ErrorText.Line(ex, Strings.Common_NotSaved);
        }
    }

    /// <summary>What a change queued for the next run: the files it analyses again, or that there are none.</summary>
    internal static string Requeued(int added) => added switch
    {
        0 => Strings.Approvals_RequeuedNone,
        _ => L10n.Plural(added, Strings.Approvals_Requeued_One, Strings.Approvals_Requeued_Other),
    };

    /// <summary>The place of a term for the log.</summary>
    internal static string Describe(TermPlace place) => place.Kind == CandidateKind.Content ? $"group {place.Group}" : place.Kind.ToString().ToLowerInvariant();
}
