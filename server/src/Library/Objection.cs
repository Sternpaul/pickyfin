using System.Text.Json;
using System.Text.RegularExpressions;
using Pickyfin.Server.Data.Models;

namespace Pickyfin.Server.Library;

/// <summary>
/// The second opinion's objections to a title's tags, read back from its Issues lines, and the
/// tags the title would have when the admin follows them. Looking a title up again can't settle
/// a disagreement between two AIs (the check just objects again), so the admin picks a side.
/// </summary>
public static partial class Objection
{
    public const string Swap = "swap", Remove = "remove";

    /// <summary>One way to follow the second opinion: "swap" (its replacements) or "remove" (only drop what it called wrong).</summary>
    public sealed record Choice(string Id, List<string> Removed, List<string> Added, List<string> Subcategories, List<string> Moods);

    [GeneratedRegex("^Second opinion: (?<wrong>\"[^\"]+\"(?:, \"[^\"]+\")*) doesn't fit(?:; better: (?<better>.+?))?(?: \\(.*)?$")]
    private static partial Regex Line();

    /// <summary>The choices for a title; empty when the second opinion didn't object, or following it would leave no subcategory.</summary>
    public static List<Choice> Choices(MovieMetadata movie)
    {
        var wrong = new List<string>();
        var better = new List<string>();
        foreach (var match in (movie.Issue ?? "").Split('\n').Select(l => Line().Match(l)).Where(m => m.Success))
        {
            wrong.AddRange(Regex.Matches(match.Groups["wrong"].Value, "\"([^\"]+)\"").Select(m => m.Groups[1].Value));
            if (match.Groups["better"].Success) better.AddRange(match.Groups["better"].Value.Split(", "));
        }
        // never put back what it also called wrong
        better.RemoveAll(b => wrong.Contains(b, StringComparer.OrdinalIgnoreCase));

        List<string> subs = movie.SubcategorySet.Items.ToList(), moods = movie.MoodSet.Items.ToList();
        var removed = subs.Concat(moods).Where(t => wrong.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        var choices = new List<Choice>();
        if (removed.Count == 0) return choices;

        void Offer(string id, List<string> replacements)
        {
            // As many tags as the AI may give (3 subcategories, 4 moods), or as many as there were
            var newSubs = Replace(subs, wrong, replacements.Select(ClassificationVocabulary.CanonicalSubcategory), 3);
            var newMoods = Replace(moods, wrong, replacements.Select(ClassificationVocabulary.CanonicalMood), 4);
            if (newSubs.Count == 0) return;
            var added = newSubs.Except(subs, StringComparer.OrdinalIgnoreCase).Concat(newMoods.Except(moods, StringComparer.OrdinalIgnoreCase)).ToList();
            if (id == Swap && added.Count == 0) return; // the same as only removing
            choices.Add(new Choice(id, removed, added, newSubs, newMoods));
        }
        Offer(Swap, better);
        Offer(Remove, new());
        return choices;
    }

    /// <summary>Puts the replacements where the first wrong tag was (the first subcategory counts most), else at the end.</summary>
    private static List<string> Replace(List<string> tags, List<string> wrong, IEnumerable<string?> replacements, int max)
    {
        var at = tags.FindIndex(t => wrong.Contains(t, StringComparer.OrdinalIgnoreCase));
        var kept = tags.Where(t => !wrong.Contains(t, StringComparer.OrdinalIgnoreCase)).ToList();
        var room = Math.Max(0, Math.Max(max, tags.Count) - kept.Count);
        var add = replacements.Where(r => r is not null).Select(r => r!)
            .Except(kept, StringComparer.OrdinalIgnoreCase).Take(room).ToList();
        kept.InsertRange(at < 0 ? kept.Count : at, add);
        return kept;
    }

    /// <summary>Follows a choice. The tags are the admin's from now on, so no AI changes or flags them again.</summary>
    public static void Apply(MovieMetadata movie, Choice choice)
    {
        movie.Subcategories = JsonSerializer.Serialize(choice.Subcategories);
        movie.Moods = JsonSerializer.Serialize(choice.Moods);
        movie.Issue = null;
        movie.Checked = true;
        movie.Verified = true;
        movie.ManuallyEdited = true;
        movie.RedoDescribe = false;
        movie.LastUpdated = DateTime.UtcNow;
    }

    /// <summary>
    /// Whether another web lookup can help: not when it was already described from web text and
    /// the second opinion still disagrees.
    /// </summary>
    public static bool LookupHelps(MovieMetadata movie) =>
        string.IsNullOrEmpty(movie.WebNotes) || !(movie.Issue ?? "").Split('\n').Any(l => Line().IsMatch(l));
}
