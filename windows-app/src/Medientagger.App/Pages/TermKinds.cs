using Medientagger.Core;
using Medientagger.Core.Texts;

namespace Medientagger.App.Pages;

/// <summary>
/// A kind of term as the pages offer it: its name, a sentence what it means and the list its terms stand in. For
/// content terms the place has no group - the group is chosen apart (it only orders the term list).
/// </summary>
public sealed record TermKind(string Name, string Text, TermPlace Place)
{
    /// <summary>Content: the group is chosen apart.</summary>
    public bool IsContent => Place.Kind == CandidateKind.Content && Place.Group is null;

    public override string ToString() => Name; // UI Automation name of the entry (the box shows Name and Text)
}

/// <summary>The kinds of terms with the sentence that says what each means (term list, suggestions, "Change kind").</summary>
internal static class TermKinds
{
    /// <summary>Content, whatever its group: the group is chosen apart.</summary>
    internal static readonly TermPlace Content = new(CandidateKind.Content);

    /// <summary>
    /// The kinds a word can be added as or moved to, in the order of the box: content, a greeting in the image (only
    /// with a greetings group), meme topic, meme template, then the two kinds of names.
    /// </summary>
    internal static List<TermKind> All(Vocabulary v)
    {
        ArgumentNullException.ThrowIfNull(v);
        var kinds = new List<TermKind> { Kind(Content, v) };
        if (v.GreetingsGroup is { } greetings && v.Categories.ContainsKey(greetings))
        {
            kinds.Add(Kind(new TermPlace(CandidateKind.Content, greetings), v));
        }
        kinds.AddRange(new[] { CandidateKind.Topic, CandidateKind.Template, CandidateKind.Franchise, CandidateKind.Celebrity }
            .Select(k => Kind(new TermPlace(k), v)));
        return kinds;
    }

    /// <summary>The kinds of names the analysis finds (page of suggestions, card of the names): series/film/game, celebrity, template.</summary>
    internal static List<TermKind> Names(Vocabulary v) =>
        [.. new[] { CandidateKind.Franchise, CandidateKind.Celebrity, CandidateKind.Template }.Select(k => Kind(new TermPlace(k), v))];

    /// <summary>
    /// The group a content term goes to when no other is chosen (page of suggestions, "Change kind" to content): the group
    /// for own terms, in the spelling of the file if it has one of that name; created with the first term.
    /// </summary>
    internal static string OwnGroup(Vocabulary v) =>
        v.Categories.Keys.FirstOrDefault(k => string.Equals(k, Strings.Terms_OwnGroup, StringComparison.OrdinalIgnoreCase)) ?? Strings.Terms_OwnGroup;

    /// <summary>The kind of the terms of <paramref name="place"/> (a group of content terms counts as content).</summary>
    internal static TermKind Kind(TermPlace place, Vocabulary v)
    {
        ArgumentNullException.ThrowIfNull(place);
        ArgumentNullException.ThrowIfNull(v);
        return place.Kind switch
        {
            CandidateKind.Content when place.Group is not null && place.Group == v.GreetingsGroup =>
                new(Strings.Terms_KindGreeting, Strings.Terms_KindGreetingText, place),
            CandidateKind.Content => new(Strings.Terms_KindContent, Strings.Terms_KindContentText, Content),
            CandidateKind.Topic => new(Strings.Terms_KindTopic, Strings.Terms_KindTopicText, place),
            CandidateKind.Franchise => new(Strings.Terms_KindFranchise, Strings.Terms_KindFranchiseText, place),
            CandidateKind.Celebrity => new(Strings.Terms_KindCelebrity, Strings.Terms_KindCelebrityText, place),
            CandidateKind.Template => new(Strings.Terms_KindTemplate, Strings.Terms_KindTemplateText, place),
            _ => new(Strings.Terms_KindType, Strings.Terms_KindTypeText, place),
        };
    }
}
