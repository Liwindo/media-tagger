using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

using Medientagger.Core.Texts;

namespace Medientagger.Core;

public enum NameKind
{
    Franchise,
    Celebrity,
    Template,
}

/// <summary>
/// Changes vocabulary.json from the approval page without touching anything else (comments, layout, order): approve a
/// name (append it to its list; if the models named it differently, that spelling becomes an alias) or decline it
/// (list "declinedNames"). Every change raises "version". The result is validated before it replaces the file.
/// </summary>
public static class VocabularyFile
{
    // for the log when the vocabulary file could not be written and checked (the window shows its own text)
    private const string VocabularyNotSaved = "The term list could not be saved safely";

    public static string ListName(NameKind kind) => kind switch
    {
        NameKind.Franchise => "franchises",
        NameKind.Celebrity => "celebrities",
        _ => "memeTemplates",
    };

    private static IReadOnlyList<string> ListOf(Vocabulary v, NameKind kind) => kind switch
    {
        NameKind.Franchise => v.Franchises,
        NameKind.Celebrity => v.Celebrities,
        _ => v.MemeTemplates,
    };

    /// <summary>
    /// Adds <paramref name="name"/> to the list of <paramref name="kind"/>. <paramref name="proposedAs"/>: how the models
    /// named it (becomes an alias if it is spelled differently, so the plausible files are found and later proposals
    /// under that spelling are checked as this name). If <paramref name="name"/> already is a name of this kind, only
    /// that spelling is added (the user mapped the proposal to an existing name).
    /// </summary>
    public static void Approve(string path, string name, NameKind kind, string? proposedAs = null) => Approve(path, [(name, proposedAs)], kind);

    /// <summary>Several approvals of one kind in a single change of the file (vocabulary.json is synced).</summary>
    public static void Approve(string path, IReadOnlyList<(string Name, string? ProposedAs)> items, NameKind kind)
    {
        var vocab = Vocabulary.LoadFile(path);
        var list = ListOf(vocab, kind);
        var terms = new List<string>();
        var aliases = new List<(string Alias, string Target)>();
        bool Taken(string w) => vocab.Canonical(w) is not null || terms.Contains(w, StringComparer.OrdinalIgnoreCase)
                                || aliases.Any(a => string.Equals(a.Alias, w, StringComparison.OrdinalIgnoreCase));
        foreach (var (raw, proposed) in items)
        {
            var name = raw.Trim();
            if (!Vocabulary.IsValidTag(name))
            {
                throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_InvalidTag), name, Vocabulary.MaxLength));
            }
            var p = proposed?.Trim();
            var alias = p is { Length: > 0 } && !string.Equals(p, name, StringComparison.OrdinalIgnoreCase) && Vocabulary.IsValidTag(p) && !Taken(p) ? p : null;
            if (vocab.Canonical(name) is { } existing)
            {
                if (alias is not null && list.Contains(existing, StringComparer.Ordinal))
                {
                    aliases.Add((alias, existing)); // mapped to an existing name: only the spelling is new
                    continue;
                }
                throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_AlreadyThere), name, existing));
            }
            if (terms.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_Twice), name));
            }
            terms.Add(name);
            if (alias is not null)
            {
                aliases.Add((alias, name));
            }
        }
        if (terms.Count == 0 && aliases.Count == 0)
        {
            return;
        }
        bool Approved(string d) => terms.Contains(d, StringComparer.OrdinalIgnoreCase) || aliases.Any(a => string.Equals(a.Alias, d, StringComparison.OrdinalIgnoreCase));
        var declined = vocab.DeclinedNames.Where(d => !Approved(d)).ToList();
        Change(path, vocab, text =>
        {
            var edits = new List<JsonFileEdit.Edit>();
            if (terms.Count > 0)
            {
                edits.Add(JsonFileEdit.Append(text, ListName(kind), string.Join(", ", terms.Select(Json))));
            }
            if (aliases.Count > 0)
            {
                edits.Add(JsonFileEdit.AppendProperty(text, "aliases", string.Join(", ", aliases.Select(a => $"{Json(a.Alias)}: {Json(a.Target)}"))));
            }
            if (declined.Count != vocab.DeclinedNames.Count)
            {
                edits.Add(JsonFileEdit.Replace(text, "declinedNames", "[" + string.Join(", ", declined.Select(Json)) + "]"));
            }
            return edits;
        }, check => terms.All(ListOf(check, kind).Contains) && aliases.All(a => check.Aliases.GetValueOrDefault(a.Alias) == a.Target));
    }

    /// <summary>Adds the name to "declinedNames": it is no longer shown on the approval page.</summary>
    public static void Decline(string path, string name)
    {
        name = name.Trim();
        var vocab = Vocabulary.LoadFile(path);
        if (!Vocabulary.IsValidTag(name) || vocab.IsDecided(name))
        {
            return; // nothing to do (or a name we could never store)
        }
        Change(path, vocab, text => [JsonFileEdit.Append(text, "declinedNames", Json(name))], check => check.DeclinedNames.Contains(name));
    }

    /// <summary>
    /// Blocks terms (solution assistant): they stay in vocabulary.json but are never tagged again
    /// ("blockedTerms"); tags already set are dropped at once and removed from the server by the next upload.
    /// </summary>
    public static void Block(string path, IReadOnlyCollection<string> terms)
    {
        var vocab = Vocabulary.LoadFile(path);
        var add = terms.Select(t => t.Trim()).Where(t => vocab.IsTerm(t) && t != vocab.PhotoType && !vocab.BlockedTerms.Contains(t, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal).ToList();
        if (add.Count == 0)
        {
            return;
        }
        Change(path, vocab, text => [JsonFileEdit.Append(text, "blockedTerms", string.Join(", ", add.Select(Json)))],
            check => add.All(check.BlockedTerms.Contains));
    }

    /// <summary>Allows blocked terms again (the files where they can occur are analysed again, see <see cref="VocabularyChanges"/>).</summary>
    public static void Unblock(string path, IReadOnlyCollection<string> terms)
    {
        var vocab = Vocabulary.LoadFile(path);
        var keep = vocab.BlockedTerms.Where(b => !terms.Contains(b, StringComparer.Ordinal)).ToList();
        if (keep.Count == vocab.BlockedTerms.Count)
        {
            return;
        }
        Change(path, vocab, text => [JsonFileEdit.Replace(text, "blockedTerms", JsonFileEdit.JsonArray(keep))],
            check => check.BlockedTerms.SequenceEqual(keep));
    }

    /// <summary>
    /// Leaves a word out of the missing terms of the term list page, or suggests it again ("notSuggested"); every PC with
    /// this file follows. Changes no analysis.
    /// </summary>
    public static void SetNotSuggested(string path, string word, bool notSuggested)
    {
        word = word.Trim();
        var vocab = Vocabulary.LoadFile(path);
        var listed = vocab.NotSuggested.Contains(word, StringComparer.OrdinalIgnoreCase);
        if (notSuggested && !listed && Vocabulary.IsValidTag(word))
        {
            Change(path, vocab, text => [JsonFileEdit.Append(text, "notSuggested", Json(word))],
                check => check.NotSuggested.Contains(word, StringComparer.Ordinal));
        }
        else if (!notSuggested && listed)
        {
            var keep = vocab.NotSuggested.Where(w => !string.Equals(w, word, StringComparison.OrdinalIgnoreCase)).ToList();
            Change(path, vocab, text => [JsonFileEdit.Replace(text, "notSuggested", JsonFileEdit.JsonArray(keep))],
                check => check.NotSuggested.SequenceEqual(keep));
        }
    }

    /// <summary>A term to write back: kind and group as in <see cref="VocabularyChanges.Snapshot"/>.</summary>
    internal sealed record Restored(string Term, string Kind, string Group, bool Sensitive);

    /// <summary>
    /// "Add back": writes terms that went missing back into their places - content terms into their group
    /// (created if it is gone; with their "sensitive" mark), names, meme topics and templates into their lists.
    /// </summary>
    internal static void Restore(string path, IReadOnlyList<Restored> items)
    {
        var vocab = Vocabulary.LoadFile(path);
        static CandidateKind KindOf(string kind) => kind switch
        {
            "content" => CandidateKind.Content,
            "topic" => CandidateKind.Topic,
            "franchise" => CandidateKind.Franchise,
            "celebrity" => CandidateKind.Celebrity,
            "template" => CandidateKind.Template,
            _ => throw new ArgumentException("no list to write back to: " + kind, nameof(items)),
        };
        var places = items.Select(i => (i.Term, new TermPlace(KindOf(i.Kind), i.Kind == "content" ? i.Group : null))).ToList();
        Change(path, vocab, text =>
        {
            var edits = AppendEdits(text, vocab, places);
            var sensitive = items.Where(i => i.Kind == "content" && i.Sensitive).ToList();
            if (sensitive.Count > 0)
            {
                edits.Add(JsonFileEdit.Append(text, "sensitive", string.Join(", ", sensitive.Select(i => Json(i.Term)))));
            }
            return edits;
        }, check => items.All(i => check.DefinedTerms.Contains(i.Term)
                                   && (i.Kind != "content" || check.Categories.GetValueOrDefault(i.Group)?.Contains(i.Term) == true)
                                   && (!i.Sensitive || i.Kind != "content" || check.SensitiveTerms.Contains(i.Term))));
    }

    /// <summary>The lists of the kinds other than content, as named in the file.</summary>
    private static readonly (CandidateKind Kind, string List)[] KindLists =
    [
        (CandidateKind.Topic, "memeTopics"),
        (CandidateKind.Franchise, "franchises"),
        (CandidateKind.Celebrity, "celebrities"),
        (CandidateKind.Template, "memeTemplates"),
    ];

    private static string ListOf(CandidateKind kind) => KindLists.First(k => k.Kind == kind).List;

    /// <summary>
    /// The edits that append <paramref name="items"/> to their lists: one edit per list, content terms to their group;
    /// groups that are not there yet are created in one edit at the end of "categories".
    /// </summary>
    private static List<JsonFileEdit.Edit> AppendEdits(string text, Vocabulary vocab, IReadOnlyList<(string Term, TermPlace Place)> items)
    {
        static string Items(IEnumerable<(string Term, TermPlace Place)> some) => string.Join(", ", some.Select(i => Json(i.Term)));
        var edits = new List<JsonFileEdit.Edit>();
        foreach (var (kind, list) in KindLists)
        {
            var some = items.Where(i => i.Place.Kind == kind).ToList();
            if (some.Count > 0)
            {
                edits.Add(JsonFileEdit.Append(text, list, Items(some)));
            }
        }
        var newGroups = new List<string>();
        foreach (var g in items.Where(i => i.Place.Kind == CandidateKind.Content).GroupBy(i => i.Place.Group!, StringComparer.Ordinal))
        {
            if (vocab.Categories.ContainsKey(g.Key))
            {
                edits.Add(JsonFileEdit.AppendToMember(text, "categories", g.Key, Items(g)));
            }
            else
            {
                newGroups.Add($"{Json(g.Key)}: [{Items(g)}]");
            }
        }
        if (newGroups.Count > 0)
        {
            edits.Add(JsonFileEdit.AppendProperty(text, "categories", string.Join(", ", newGroups)));
        }
        return edits;
    }

    /// <summary>
    /// Where <paramref name="term"/> stands in a list the term list page edits (exact spelling): its kind and, for a
    /// content term, its group. Null for an image type or a word that is no term.
    /// </summary>
    public static TermPlace? PlaceOf(Vocabulary vocab, string term)
    {
        ArgumentNullException.ThrowIfNull(vocab);
        foreach (var (group, words) in vocab.Categories)
        {
            if (words.Contains(term, StringComparer.Ordinal))
            {
                return new(CandidateKind.Content, group);
            }
        }
        return vocab.MemeTopics.Contains(term, StringComparer.Ordinal) ? new(CandidateKind.Topic)
            : vocab.Franchises.Contains(term, StringComparer.Ordinal) ? new(CandidateKind.Franchise)
            : vocab.Celebrities.Contains(term, StringComparer.Ordinal) ? new(CandidateKind.Celebrity)
            : vocab.MemeTemplates.Contains(term, StringComparer.Ordinal) ? new(CandidateKind.Template)
            : null;
    }

    private static bool IsName(CandidateKind kind) => kind is CandidateKind.Franchise or CandidateKind.Celebrity or CandidateKind.Template;

    /// <summary>
    /// A place a term can be added or moved to: a group (created if it is not there; its name checked like
    /// <see cref="AddGroup"/>), the meme topics or a list of names. Throws for any other list.
    /// </summary>
    private static void CheckPlace(Vocabulary vocab, TermPlace place)
    {
        if (place.Kind is not (CandidateKind.Content or CandidateKind.Topic) && !IsName(place.Kind)
            || place.Kind == CandidateKind.Content && place.Group is null)
        {
            throw new ArgumentException("no list the term list page edits: " + place, nameof(place));
        }
        if (place.Kind == CandidateKind.Content && !vocab.Categories.ContainsKey(place.Group!))
        {
            CheckGroupName(vocab, place.Group!);
        }
    }

    /// <summary>
    /// The terms as they will be written, after the same checks as the file and the approval page: each place one the
    /// page edits, each term a valid tag, no term or other word for one yet, and no word twice.
    /// </summary>
    private static List<(string Term, TermPlace Place)> CheckNew(Vocabulary vocab, IReadOnlyList<(string Term, TermPlace Place)> items)
    {
        var result = new List<(string Term, TermPlace Place)>();
        foreach (var (term, place) in items)
        {
            ArgumentNullException.ThrowIfNull(place);
            CheckPlace(vocab, place);
            var name = term.Trim();
            if (!Vocabulary.IsValidTag(name))
            {
                throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_InvalidTag), name, Vocabulary.MaxLength));
            }
            if (vocab.Canonical(name) is { } existing)
            {
                throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_AlreadyThere), name, existing));
            }
            if (result.Exists(r => string.Equals(r.Term, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_Twice), name));
            }
            result.Add((name, place));
        }
        return result;
    }

    private static List<JsonFileEdit.Edit> AddEdits(string text, Vocabulary vocab, IReadOnlyList<(string Term, TermPlace Place)> items)
    {
        var edits = AppendEdits(text, vocab, items);
        // a declined name may not be a term at the same time: taking it up undoes the decline
        var declined = vocab.DeclinedNames.Where(d => !items.Any(i => string.Equals(d, i.Term, StringComparison.OrdinalIgnoreCase))).ToList();
        if (declined.Count != vocab.DeclinedNames.Count)
        {
            edits.Add(JsonFileEdit.Replace(text, "declinedNames", JsonFileEdit.JsonArray(declined)));
        }
        return edits;
    }

    /// <summary>
    /// Adds <paramref name="term"/> to the list of <paramref name="place"/> (term list page); a group that is not there
    /// is created. Refused with a text for the user: not a valid tag, already a term or another word for one. A declined
    /// name leaves "declinedNames".
    /// </summary>
    public static void Add(string path, string term, TermPlace place) => Add(path, [(term, place)]);

    /// <summary>
    /// Several terms in one change of the file (page of suggestions; vocabulary.json is synced), each as
    /// <see cref="Add(string, string, TermPlace)"/> would add it. Refused as a whole, before anything is written, if one
    /// of them cannot be added or two of them are the same word.
    /// </summary>
    public static void Add(string path, IReadOnlyList<(string Term, TermPlace Place)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var vocab = Vocabulary.LoadFile(path);
        var added = CheckNew(vocab, items);
        if (added.Count == 0)
        {
            return;
        }
        Change(path, vocab, text => AddEdits(text, vocab, added),
            check => added.All(a => PlaceOf(check, a.Term) == a.Place) && check.DefinedCount == vocab.DefinedCount + added.Count);
    }

    /// <summary>
    /// The term list in effect as it would be after <see cref="Add(string, string, TermPlace)"/> (nothing is written;
    /// blocked terms left out) - to count before asking which files it would analyse again.
    /// </summary>
    internal static Vocabulary WithAdded(string path, string term, TermPlace place) => WithAdded(path, [(term, place)]);

    /// <summary>The term list in effect as it would be after adding all of <paramref name="items"/> (nothing is written).</summary>
    internal static Vocabulary WithAdded(string path, IReadOnlyList<(string Term, TermPlace Place)> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        var vocab = Vocabulary.LoadFile(path);
        var added = CheckNew(vocab, items);
        var text = JsonFileEdit.Read(path);
        return Vocabulary.FromText(JsonFileEdit.Render(text, AddEdits(text, vocab, added)));
    }

    /// <summary>
    /// A group name as it will be written: trimmed, 1 to <see cref="Vocabulary.MaxLength"/> characters without control
    /// characters, and no other group of that name (letter case ignored; <paramref name="renamed"/> is the group being
    /// renamed). Refused with a text for the user.
    /// </summary>
    private static string CheckGroupName(Vocabulary vocab, string name, string? renamed = null)
    {
        var n = (name ?? "").Trim();
        if (n.Length == 0 || n.Length > Vocabulary.MaxLength || n.Any(char.IsControl))
        {
            throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_InvalidGroup), Vocabulary.MaxLength));
        }
        if (vocab.Categories.Keys.FirstOrDefault(k => k != renamed && string.Equals(k, n, StringComparison.OrdinalIgnoreCase)) is { } taken)
        {
            throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_GroupThere), taken));
        }
        return n;
    }

    /// <summary>A group of content terms is only a folder of the list; the greetings group also changes the analysis.</summary>
    private static void CheckOwnGroup(Vocabulary vocab, string group)
    {
        if (!vocab.Categories.ContainsKey(group) || group == vocab.GreetingsGroup)
        {
            throw new ArgumentException("not a group the term list page edits: " + group, nameof(group));
        }
    }

    /// <summary>Adds an empty group at the end of "categories". Refused with a text for the user: see <see cref="CheckGroupName"/>.</summary>
    public static void AddGroup(string path, string name)
    {
        var vocab = Vocabulary.LoadFile(path);
        var n = CheckGroupName(vocab, name);
        Change(path, vocab, text => [JsonFileEdit.AppendProperty(text, "categories", $"{Json(n)}: []")],
            check => check.Categories.TryGetValue(n, out var terms) && terms.Count == 0);
    }

    /// <summary>
    /// Renames a group in place: its terms, their marks and its position stay. The greetings group is not renamed (it is
    /// named in "greetingsGroup"). Refused with a text for the user: see <see cref="CheckGroupName"/>.
    /// </summary>
    public static void RenameGroup(string path, string group, string name)
    {
        var vocab = Vocabulary.LoadFile(path);
        CheckOwnGroup(vocab, group);
        var n = CheckGroupName(vocab, name, renamed: group);
        if (n == group)
        {
            return;
        }
        var terms = vocab.Categories[group];
        Change(path, vocab, text => [JsonFileEdit.RenameMember(text, "categories", group, n) ?? throw new ConfigException(VocabularyNotSaved)],
            check => !check.Categories.ContainsKey(group) && check.Categories.TryGetValue(n, out var now) && now.SequenceEqual(terms));
    }

    /// <summary>Removes an empty group; a group with terms is refused with a text for the user, the greetings group always.</summary>
    public static void RemoveGroup(string path, string group)
    {
        var vocab = Vocabulary.LoadFile(path);
        CheckOwnGroup(vocab, group);
        if (vocab.Categories[group].Count > 0)
        {
            throw new ConfigException(LocalText.Of(nameof(Strings.Vocab_GroupNotEmpty), group));
        }
        Change(path, vocab, text => [JsonFileEdit.RemoveMember(text, "categories", group) ?? throw new ConfigException(VocabularyNotSaved)],
            check => !check.Categories.ContainsKey(group));
    }

    /// <summary>
    /// Moves <paramref name="term"/> to <paramref name="to"/>: another group (created if it is not there) or another kind.
    /// Its other words and its block stay with it; the "sensitive" mark only stays on a content term (names are always
    /// sensitive, topics never). Only into or out of the greetings group, or to another kind, changes the analysis (see
    /// <see cref="VocabularyChanges"/>).
    /// </summary>
    public static void Move(string path, string term, TermPlace to)
    {
        ArgumentNullException.ThrowIfNull(to);
        var vocab = Vocabulary.LoadFile(path);
        var from = CheckMove(vocab, term, to);
        Change(path, vocab, text => MoveEdits(text, vocab, term, from, to), check => PlaceOf(check, term) == to);
    }

    /// <summary>The term list in effect as it would be after <see cref="Move"/> (nothing is written) - to count the files it analyses again.</summary>
    internal static Vocabulary WithMoved(string path, string term, TermPlace to)
    {
        ArgumentNullException.ThrowIfNull(to);
        var vocab = Vocabulary.LoadFile(path);
        var from = CheckMove(vocab, term, to);
        var text = JsonFileEdit.Read(path);
        return Vocabulary.FromText(JsonFileEdit.Render(text, MoveEdits(text, vocab, term, from, to)));
    }

    private static TermPlace CheckMove(Vocabulary vocab, string term, TermPlace to)
    {
        if (PlaceOf(vocab, term) is not { } from)
        {
            throw new ArgumentException("not a term the term list page edits: " + term, nameof(term));
        }
        CheckPlace(vocab, to);
        if (from == to)
        {
            throw new ArgumentException("the term is there already: " + term, nameof(to));
        }
        return from;
    }

    private static List<JsonFileEdit.Edit> MoveEdits(string text, Vocabulary vocab, string term, TermPlace from, TermPlace to)
    {
        var edits = new List<JsonFileEdit.Edit?>
        {
            from.Kind == CandidateKind.Content
                ? JsonFileEdit.RemoveItem(text, "categories", from.Group, term)
                : JsonFileEdit.RemoveItem(text, ListOf(from.Kind), null, term),
        };
        edits.AddRange(AppendEdits(text, vocab, [(term, to)]));
        if (to.Kind != CandidateKind.Content && vocab.SensitiveTerms.Contains(term))
        {
            edits.Add(JsonFileEdit.RemoveItem(text, "sensitive", null, term));
        }
        return edits.Any(e => e is null) ? throw new ConfigException(VocabularyNotSaved) : [.. edits.Select(e => e!)];
    }

    /// <summary>
    /// Removes <paramref name="term"/> from its list (term list page) together with what refers to it: its "sensitive"
    /// mark, its block and the other words for it. A removed name is declined with its other spellings, so the approval
    /// page does not offer it again. Image types are never removed. Only this term may be missing afterwards.
    /// </summary>
    public static void Remove(string path, string term)
    {
        var vocab = Vocabulary.LoadFile(path);
        if (PlaceOf(vocab, term) is not { } place)
        {
            throw new ArgumentException("not a term the term list page edits: " + term, nameof(term));
        }
        var aliases = vocab.Aliases.Where(a => a.Value == term).Select(a => a.Key).ToList();
        Change(path, vocab, text =>
        {
            var edits = new List<JsonFileEdit.Edit?>
            {
                place.Kind switch
                {
                    CandidateKind.Content => JsonFileEdit.RemoveItem(text, "categories", place.Group, term),
                    CandidateKind.Topic => JsonFileEdit.RemoveItem(text, "memeTopics", null, term),
                    CandidateKind.Franchise => JsonFileEdit.RemoveItem(text, "franchises", null, term),
                    CandidateKind.Celebrity => JsonFileEdit.RemoveItem(text, "celebrities", null, term),
                    _ => JsonFileEdit.RemoveItem(text, "memeTemplates", null, term),
                },
            };
            if (vocab.SensitiveTerms.Contains(term))
            {
                edits.Add(JsonFileEdit.RemoveItem(text, "sensitive", null, term));
            }
            if (vocab.BlockedTerms.Contains(term, StringComparer.Ordinal))
            {
                edits.Add(JsonFileEdit.RemoveItem(text, "blockedTerms", null, term));
            }
            edits.AddRange(aliases.Select(a => JsonFileEdit.RemoveMember(text, "aliases", a)));
            if (IsName(place.Kind))
            {
                var decline = aliases.Prepend(term).Where(d => !vocab.DeclinedNames.Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();
                if (decline.Count > 0)
                {
                    edits.Add(JsonFileEdit.Append(text, "declinedNames", string.Join(", ", decline.Select(Json))));
                }
            }
            return edits.Any(e => e is null) ? throw new ConfigException(VocabularyNotSaved) : [.. edits.Select(e => e!)];
        }, check => !check.DefinedTerms.Contains(term) && aliases.All(a => !check.Aliases.ContainsKey(a)),
        removing: term);
    }

    private static string Json(string s) => JsonFileEdit.Json(s);

    /// <summary>
    /// One checked change of vocabulary.json; every change raises "version". Nothing defined is ever lost - except
    /// <paramref name="removing"/>: then exactly that term is gone and every other one still there.
    /// </summary>
    private static void Change(string path, Vocabulary before, Func<string, List<JsonFileEdit.Edit>> edits, Func<Vocabulary, bool> applied,
        string? removing = null) =>
        JsonFileEdit.Apply(path, text =>
        {
            var list = edits(text);
            list.Add(JsonFileEdit.Replace(text, "version", (before.Version + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return list;
        }, tmp =>
        {
            var check = Vocabulary.LoadFile(tmp); // throws on anything invalid
            var kept = removing is null
                ? check.DefinedCount >= before.DefinedCount
                : check.DefinedTerms.SetEquals(before.DefinedTerms.Where(t => t != removing));
            return check.Version == before.Version + 1 && applied(check) && kept;
        }, VocabularyNotSaved);
}

/// <summary>A place in the term list: the kind of term and, for a content term, its group.</summary>
public sealed record TermPlace(CandidateKind Kind, string? Group = null);