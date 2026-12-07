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

    /// <summary>A term to write back: kind and group as in <see cref="VocabularyChanges.Snapshot"/>.</summary>
    internal sealed record Restored(string Term, string Kind, string Group, bool Sensitive);

    /// <summary>
    /// "Add back": writes terms that went missing back into their places - content terms into their group
    /// (created if it is gone; with their "sensitive" mark), names, meme topics and templates into their lists.
    /// </summary>
    internal static void Restore(string path, IReadOnlyList<Restored> items)
    {
        var vocab = Vocabulary.LoadFile(path);
        static string Items(IEnumerable<Restored> r) => string.Join(", ", r.Select(i => Json(i.Term)));
        Change(path, vocab, text =>
        {
            var edits = new List<JsonFileEdit.Edit>();
            foreach (var (list, kind) in new[] { ("franchises", "franchise"), ("celebrities", "celebrity"), ("memeTopics", "topic"), ("memeTemplates", "template") })
            {
                var some = items.Where(i => i.Kind == kind).ToList();
                if (some.Count > 0)
                {
                    edits.Add(JsonFileEdit.Append(text, list, Items(some)));
                }
            }
            var content = items.Where(i => i.Kind == "content").ToList();
            var newGroups = new List<string>();
            foreach (var g in content.GroupBy(i => i.Group, StringComparer.Ordinal))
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
            var sensitive = content.Where(i => i.Sensitive).ToList();
            if (sensitive.Count > 0)
            {
                edits.Add(JsonFileEdit.Append(text, "sensitive", Items(sensitive)));
            }
            return edits;
        }, check => items.All(i => check.DefinedTerms.Contains(i.Term)
                                   && (i.Kind != "content" || check.Categories.GetValueOrDefault(i.Group)?.Contains(i.Term) == true)
                                   && (!i.Sensitive || i.Kind != "content" || check.SensitiveTerms.Contains(i.Term))));
    }

    private static string Json(string s) => JsonFileEdit.Json(s);

    /// <summary>One checked change of vocabulary.json; every change raises "version". Nothing defined is ever lost.</summary>
    private static void Change(string path, Vocabulary before, Func<string, List<JsonFileEdit.Edit>> edits, Func<Vocabulary, bool> applied) =>
        JsonFileEdit.Apply(path, text =>
        {
            var list = edits(text);
            list.Add(JsonFileEdit.Replace(text, "version", (before.Version + 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
            return list;
        }, tmp =>
        {
            var check = Vocabulary.LoadFile(tmp); // throws on anything invalid
            return check.Version == before.Version + 1 && applied(check) && check.DefinedCount >= before.DefinedCount;
        }, Strings.Vocab_NotSaved);
}