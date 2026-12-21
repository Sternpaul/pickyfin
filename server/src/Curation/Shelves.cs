using System.Globalization;
using System.Text.Json;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Library;

namespace Pickyfin.Server.Curation;

/// <summary>What the admin changed about one person's shelves (Users.Shelves, JSON).</summary>
public sealed class UserShelves
{
    /// <summary>Shelves always shown, at the top, in this order (shelf keys).</summary>
    public List<string> Pinned { get; set; } = new();
    /// <summary>Shelves (or "family:…" for a whole kind) never shown to them.</summary>
    public List<string> Hidden { get; set; } = new();
    /// <summary>Letterboxd lists (file names) on for them even where they're off for everyone.</summary>
    public List<string> ListsOn { get; set; } = new();
    /// <summary>Shelves the admin made for them, titles picked by hand.</summary>
    public List<OwnShelf> Own { get; set; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsEmpty => Pinned.Count == 0 && Hidden.Count == 0 && ListsOn.Count == 0 && Own.Count == 0;

    public static UserShelves Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<UserShelves>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    public string? ToJson() => IsEmpty ? null : JsonSerializer.Serialize(this);
}

public sealed class OwnShelf
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>"movie" or "series".</summary>
    public string Kind { get; set; } = MovieMetadata.MovieKind;
    public List<Guid> Items { get; set; } = new();
}

/// <summary>
/// One shelf on a library page: a key that stays the same between builds (for pins, hiding and
/// the TV's memory of what it showed lately), its title, its family (the kind of shelf, for
/// variety and switching off), how likely it comes up (weight), and its titles in order.
/// Time: "d" suits the day better, "n" late evenings.
/// </summary>
public sealed record Shelf(string Key, string Title, string Family, double Weight, List<Guid> Items)
{
    public string? Time { get; init; }
    /// <summary>Titles already watched stay in (the popular list: it's Letterboxd's order as it is).</summary>
    public bool KeepWatched { get; init; }
    /// <summary>For "Continue …": watched of in-the-library, e.g. "12/30".</summary>
    public string? Progress { get; init; }
    /// <summary>A short note for the admin page: how many there are, what it's from.</summary>
    public string? Note { get; init; }
    /// <summary>A list's whole order in the library, watched ones too: the TV's "See all".</summary>
    public List<Guid> All { get; init; } = new();
}

/// <summary>Everything for one person and one kind (films or series). The TV picks from it on every visit.</summary>
public sealed record ShelfSet(List<Shelf> Shelves, List<string> Pinned, List<string> Constant, List<string> Personal)
{
    public static readonly ShelfSet Empty = new(new(), new(), new(), new());
    /// <summary>Every list with titles in the library, for the TV's Lists page: Family is its
    /// section, Progress "seen/in library", All its order. Not shelves: never drawn.</summary>
    public List<Shelf> Lists { get; init; } = new();
    public Shelf? Find(string key) => Shelves.FirstOrDefault(s => s.Key == key);
}

/// <summary>What a person's shelves are made from.</summary>
public sealed record ShelfInput(
    string Kind,
    /// <summary>Titles of this kind the person may see (in libraries that count).</summary>
    IReadOnlyList<MovieMetadata> Titles,
    /// <summary>Finished or started (a series), here or on Letterboxd.</summary>
    ISet<Guid> Watched,
    BriefProfile? Brief,
    /// <summary>Films that shape their taste, newest first.</summary>
    IReadOnlyList<MovieMetadata> History,
    ISet<Guid> TakenOut,
    Charts.Data Charts,
    UserShelves Edits,
    DateOnly Today,
    Guid UserId)
{
    /// <summary>The audio language they set in Jellyfin ("de"), and the country the server is set to ("Germany").</summary>
    public string? Language { get; init; }
    public string? Country { get; init; }
}

/// <summary>
/// Builds the shelves the TV's library pages rotate through: from the tags (kinds, moods, how a
/// title feels, where and when it's set, what it's based on), from acclaim and directors, from
/// Letterboxd lists, and from the time of year (Moments). The admin can switch kinds of shelves
/// and lists off for everyone, and pin, hide or add shelves per person.
/// </summary>
public static class Shelves
{
    public const int Cap = 40, MinTitles = 12;
    /// <summary>A tag with more unwatched titles than this is too broad for a shelf of its own ("Action"): it's split by mood and decade.</summary>
    public const int BigTag = 150;
    /// <summary>At most this many shelves of a family (the likeliest ones), so every family gets its turn.</summary>
    private static readonly Dictionary<string, int> FamilyCaps = new()
    {
        ["kind"] = 45, ["kindmood"] = 30, ["kindera"] = 20, ["mood"] = 24, ["occasion"] = 4, ["feel"] = 8, ["place"] = 24,
        ["country"] = 20, ["based"] = 6, ["acclaim"] = 3, ["decade"] = 12, ["people"] = 25, ["format"] = 2,
        // No cap for lists: each is its own, and a visit shows at most 3
    };

    /// <summary>Kinds of shelves, for switching off and for variety on the TV.</summary>
    public static readonly IReadOnlyList<(string Key, string Name, string About)> Families = new[]
    {
        ("popular", "Popular this week", "Letterboxd's popular films this week (films) and TMDB's trending series (series), in their order"),
        ("moment", "Time of year", "Christmas, Halloween, Karneval, the seasons…"),
        ("lists", "Letterboxd lists", "Official and famous Letterboxd lists, in their order"),
        ("continue", "Continue a list", "Lists someone has started: the rest of it, with their progress"),
        ("personal", "From their taste", "More from directors they keep watching"),
        ("kind", "Kinds", "Heist, Space Opera, Slasher… (only the narrower ones)"),
        ("kindmood", "Kinds by mood", "Tense Psychological Thriller, Funny Animated Family…"),
        ("kindera", "Kinds by decade", "Western from the 1960s…"),
        ("mood", "Moods", "Cozy films, Bleak films… (broad moods split by decade)"),
        ("occasion", "Occasions", "Date night, family night, with friends"),
        ("feel", "How it feels", "Fast-paced, slow burns, happy endings, short ones, long ones"),
        ("place", "Where and when", "Set in Tokyo, set in space, set in the 1960s"),
        ("country", "Countries", "Films from Japan…"),
        ("based", "Based on", "True stories, novels, comics, the stage"),
        ("acclaim", "Acclaim", "Oscar winners, Letterboxd's highest rated, hidden gems"),
        ("decade", "Decades", "From the 1970s…"),
        ("people", "Directors", "Directed by … (5 or more unwatched)"),
        ("format", "Series formats", "Miniseries, anthologies"),
        ("own", "Made by you", "Shelves you made for one person"),
    };

    /// <summary>List sections off unless switched on: monthly reports, anticipation and archived lists.</summary>
    public static readonly string[] DefaultSectionsOff = { "Top Films Report", "Most Anticipated Leaderboard", "Archived Lists" };
    /// <summary>Lists off unless switched on by themselves, by words in their name.</summary>
    private static readonly string[] ListWordsOff = { "adult", "popular this week", "most anticipated" };

    private static readonly HashSet<string> NightTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "dark", "bleak", "eerie", "disturbing", "tense", "chilling", "paranoid", "claustrophobic", "gritty", "suspenseful",
        "Supernatural Horror", "Psychological Horror", "Folk Horror", "Body Horror", "Cosmic Horror", "Slasher", "Found Footage",
        "Zombie", "Vampire", "Monster Movie", "Serial Killer", "Erotic Thriller", "Neo-Noir", "Film Noir", "Psychological Thriller",
    };
    private static readonly HashSet<string> DayTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "feel-good", "funny", "heartwarming", "uplifting", "playful", "whimsical", "cozy", "hopeful", "inspiring", "family",
        "Animated Family", "Fairy Tale", "Adventure", "Slapstick", "Buddy Comedy", "Romantic Comedy", "Musical", "Kids Animation",
    };

    public static bool IsListOn(Charts.ListInfo list, ServerSettings s, UserShelves? edits = null)
    {
        if (edits is not null && (edits.ListsOn.Contains(list.File, StringComparer.OrdinalIgnoreCase) || edits.Pinned.Contains(ListKey(list.File)))) return true;
        if (edits is not null && edits.Hidden.Contains(ListKey(list.File))) return false;
        if (s.ListsOn.Contains(list.File, StringComparer.OrdinalIgnoreCase)) return true;
        if (s.ListsOff.Contains(list.File, StringComparer.OrdinalIgnoreCase)) return false;
        if (s.ListSectionsOff.Contains(list.Section, StringComparer.OrdinalIgnoreCase)) return false;
        // Someone's own watchlist ("…-watchlist.json"), not lists like "Films on the Most Watchlists"
        if (list.File.EndsWith("watchlist.json", StringComparison.OrdinalIgnoreCase)) return false;
        return !ListWordsOff.Any(w => list.Name.Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    public static string ListKey(string file) => "list:" + file;

    /// <summary>
    /// A list's name on the TV: "Top 100 German Films" is "Top German Films", as the library
    /// rarely has all 100. Numbers that belong to a name stay (1001 Movies…, IMDb Top 250).
    /// </summary>
    public static string ListTitle(string name)
    {
        var year = System.Text.RegularExpressions.Regex.Match(name, @"^(\d{4}) Top \d+$");
        if (year.Success) return "Top Films of " + year.Groups[1].Value;
        var top = System.Text.RegularExpressions.Regex.Match(name, @"^Top \d[\d,]* (.+)$");
        if (!top.Success) return name;
        var rest = top.Groups[1].Value;
        // "Top 50 Most Rewatched…", "Top 100 Best Picture Nominees…": reads better without "Top"
        return new[] { "Most ", "Fastest ", "Best ", "Popular " }.Any(w => rest.StartsWith(w, StringComparison.Ordinal)) ? rest : "Top " + rest;
    }

    /// <summary>How much a section of lists matters; ones not named here (new ones too) count 0.8.</summary>
    private static readonly Dictionary<string, double> SectionWeight = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Core Lists"] = 1.4, ["By Genre & Style"] = 1.3, ["By Decade"] = 1.3, ["Festival Award Winners"] = 1.3, ["By Country & Region"] = 1.1,
        ["Famous Community Lists"] = 0.6, ["Diverse Voices"] = 0.8, ["Year in Review"] = 0.7, ["Underseen Lists"] = 0.6,
        ["Miscellaneous"] = 0.5, ["Most Fans Lists"] = 0.4,
    };
    /// <summary>Widely known lists, by words in their name.</summary>
    private static readonly string[] KnownListWords =
    {
        "letterboxd top", "imdb", "sight & sound", "they shoot pictures", "1001 movies", "criterion", "afi's", "roger ebert",
        "new york times", "empire's", "best picture (", "palme d'or winners",
    };

    /// <summary>
    /// How often a list comes up next to the others, about 0.2 to 3.3: widely known ones most, then
    /// by section, and more the more of it is in the library (a list with a tenth of its films
    /// there comes up about a third as often as a complete one).
    /// </summary>
    public static double ListImportance(Charts.ListInfo list, int inLibrary)
    {
        var known = !DefaultSectionsOff.Contains(list.Section, StringComparer.OrdinalIgnoreCase)
            && KnownListWords.Any(w => list.Name.Replace('’', '\'').Contains(w, StringComparison.OrdinalIgnoreCase));
        var part = list.Total > 0 ? Math.Min(1, inLibrary / (double)list.Total) : 0.5;
        return (known ? 2.2 : SectionWeight.GetValueOrDefault(list.Section, 0.8)) * (0.4 + 1.1 * part);
    }
    /// <summary>The same in words, for the admin page.</summary>
    public static string HowOften(double importance) => importance >= 1.5 ? "often" : importance >= 0.6 ? "sometimes" : "rarely";

    /// <summary>All shelves for one person and one kind.</summary>
    public static ShelfSet Build(ShelfInput input, ServerSettings s)
    {
        if (!s.ShelvesOn) return ShelfSet.Empty;
        var series = input.Kind == MovieMetadata.SeriesKind;
        var noun = series ? "series" : "films";
        var edits = input.Edits;
        var familiesOff = s.ShelfFamiliesOff.Concat(edits.Hidden.Where(h => h.StartsWith("family:")).Select(h => h[7..]))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hidden = edits.Hidden.ToHashSet();
        var forced = edits.Pinned.ToHashSet();
        var brief = input.Brief;

        // The same film can be in two libraries: once, by IMDb id (or title and year)
        var titles = input.Titles.Where(t => t.Kind == input.Kind)
            .GroupBy(Identity).Select(g => g.OrderByDescending(m => m.IsClassified).First()).ToList();
        var watchedIdentities = input.Titles.Where(t => input.Watched.Contains(t.ItemId)).Select(Identity).ToHashSet();
        bool IsWatched(MovieMetadata m) => watchedIdentities.Contains(Identity(m));
        bool Allowed(MovieMetadata m) => !input.TakenOut.Contains(m.ItemId) && (brief is null || !m.IsClassified || !Curator.IsAvoided(m, brief));
        var open = titles.Where(m => !IsWatched(m) && Allowed(m)).ToList();
        var byId = titles.ToDictionary(t => t.ItemId);

        var moments = Moments.Active(input.Today, s);
        var shelves = new List<Shelf>();
        var pinned = new List<string>();
        var constant = new List<string>();
        var personal = new List<string>();
        var random = new Random(Seed(input.UserId, input.Kind, input.Today));
        var noise = titles.ToDictionary(t => t.ItemId, _ => Gumbel(random));

        double Taste(MovieMetadata m)
        {
            if (brief is null || !m.IsClassified) return 0;
            var plus = m.SubcategorySet.Items.Count(t => brief.Subcategories.Contains(t, StringComparer.OrdinalIgnoreCase))
                + m.MoodSet.Items.Count(t => brief.Moods.Contains(t, StringComparer.OrdinalIgnoreCase));
            var minus = m.SubcategorySet.Items.Count(t => brief.LessSubcategories.Contains(t, StringComparer.OrdinalIgnoreCase))
                + m.MoodSet.Items.Count(t => brief.LessMoods.Contains(t, StringComparer.OrdinalIgnoreCase));
            return 0.5 * Math.Min(plus, 2) - 0.8 * Math.Min(minus, 2);
        }
        // Good titles first, different ones each day: quality, their taste, and a day's chance
        List<Guid> Sample(IEnumerable<MovieMetadata> members) => members
            .OrderByDescending(m => (m.RealRating ?? 6.0) + Taste(m) + 0.9 * noise[m.ItemId])
            .Take(Cap).Select(m => m.ItemId).ToList();

        double MomentBoost(IEnumerable<string> tags, string? name = null)
        {
            var set = tags.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var boost = 1.0;
            foreach (var m in moments)
            {
                // What defines the moment counts fully; a mood or occasion it brings only a little
                var hit = m.Subcategories.Any(set.Contains) || m.Keywords.Any(set.Contains)
                    || (name is not null && m.ListWords.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase)));
                if (hit) boost = Math.Max(boost, m.Boost);
                else if (m.Moods.Any(set.Contains) || m.Occasions.Any(set.Contains)) boost = Math.Max(boost, Math.Sqrt(m.Boost));
            }
            return boost;
        }
        double TasteBoost(IEnumerable<string> tags)
        {
            if (brief is null) return 1;
            var list = tags.ToList();
            if (list.Any(t => brief.Subcategories.Contains(t, StringComparer.OrdinalIgnoreCase) || brief.Moods.Contains(t, StringComparer.OrdinalIgnoreCase))) return 1.6;
            if (list.Any(t => brief.LessSubcategories.Contains(t, StringComparer.OrdinalIgnoreCase) || brief.LessMoods.Contains(t, StringComparer.OrdinalIgnoreCase))) return 0.4;
            return 1;
        }
        // Where they like films from, 1 (a hint) to 3 (named in their description): the description,
        // what they watch more of than the library would suggest, their audio language, the server's
        // country. US and English films are most of any library: no hint
        const string Us = "United States of America";
        var origins = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        void Likes(string? origin, double much) { if (origin is not null) origins[origin] = Math.Max(much, origins.GetValueOrDefault(origin)); }
        if (input.Country != Us) Likes(input.Country, 1);
        if (input.Language != "en") Likes(input.Language, 1.5);
        var seenFrom = input.History.SelectMany(m => Countries(m.Countries).Distinct()).GroupBy(c => c).ToDictionary(g => g.Key, g => g.Count());
        foreach (var (country, n) in seenFrom.Where(c => c.Key != Us && c.Value >= 5))
        {
            var usual = titles.Count(m => Countries(m.Countries).Contains(country)) / (double)Math.Max(titles.Count, 1);
            if (n / (double)input.History.Count >= 2 * usual) Likes(country, 1.5);
        }
        foreach (var origin in (brief?.Countries ?? new()).Concat(brief?.Languages ?? new())) Likes(origin, brief!.WeightOf(origin));
        double FromLiked(MovieMetadata m) => origins.Count == 0 ? 0 : Countries(m.Countries).Append(Origins.Language(m.OriginalLanguage) ?? "")
            .Max(o => origins.GetValueOrDefault(o));
        var usualFrom = titles.Select(FromLiked).DefaultIfEmpty(0).Average();
        var usualTaste = titles.Select(Taste).DefaultIfEmpty(0).Average();

        // How well a group of titles fits them next to the library as a whole: 0.5 (what they want
        // less of) over 1 (no more than anything else) to about 3
        double Fit(IReadOnlyCollection<MovieMetadata> members)
        {
            if (members.Count == 0) return 1;
            var from = 1 + 0.5 * Math.Max(0, members.Average(FromLiked) - usualFrom);
            var taste = Math.Clamp(1 + 0.8 * (members.Average(Taste) - usualTaste), 0.5, 1.6);
            return Math.Clamp(from * taste, 0.5, 3);
        }
        static string? TimeOf(IEnumerable<string> tags)
        {
            var list = tags.ToList();
            return list.Any(NightTags.Contains) ? "n" : list.Any(DayTags.Contains) ? "d" : null;
        }

        // Adds a shelf of open titles (sampled), if there are enough and it isn't switched off
        bool Add(string key, string title, string family, double weight, IReadOnlyCollection<MovieMetadata> members, string[] tags, int min = MinTitles, string? note = null)
        {
            if (familiesOff.Contains(family) || hidden.Contains(key) || shelves.Any(x => x.Key == key)) return false;
            if (members.Count < (forced.Contains(key) ? 1 : min)) return false;
            var w = weight * MomentBoost(tags) * TasteBoost(tags);
            shelves.Add(new Shelf(key, title, family, Math.Round(w, 2), Sample(members)) { Time = TimeOf(tags), Note = note ?? $"{members.Count} unwatched" });
            return true;
        }

        // ---- Popular this week / trending series: in their order, watched ones too ----
        if (!familiesOff.Contains("popular") && !hidden.Contains("popular"))
        {
            var matcher = new Charts.Matcher(titles);
            var items = series
                ? input.Charts.TrendingTv.Select(matcher.FindSeries)
                : input.Charts.Popular.Select(m => matcher.Find(m));
            var found = items.Where(i => i is { } id && byId.TryGetValue(id, out var t) && Allowed(t)).Select(i => i!.Value).Distinct().ToList();
            if (found.Count > 0)
            {
                shelves.Add(new Shelf("popular", series ? "Series trending this week" : "Popular this week", "popular", 1, found)
                { KeepWatched = true, Note = series ? $"{found.Count} of TMDB's trending series" : $"{found.Count} of Letterboxd's {input.Charts.Popular.Count}" });
                constant.Add("popular");
            }
        }

        // ---- The time of year ----
        foreach (var m in moments.Where(m => m.ShelfTitle is not null))
        {
            var key = "moment:" + m.Key;
            var members = open.Where(m.Defines).ToList();
            if (Add(key, m.ShelfTitle!, "moment", m.Pinned ? 3 : 2.5, members, m.Subcategories.Concat(m.Keywords).ToArray(), min: 8, note: $"{members.Count} unwatched · {m.Name}")
                && m.Pinned) pinned.Add(key);
        }

        // ---- Made by the admin for this person ----
        foreach (var own in edits.Own.Where(o => o.Kind == input.Kind))
        {
            if (familiesOff.Contains("own")) break;
            var items = own.Items.Where(i => byId.TryGetValue(i, out var t) && !IsWatched(t)).Take(Cap * 2).ToList();
            if (items.Count == 0) continue;
            shelves.Add(new Shelf(own.Key, own.Title, "own", 2, items) { Note = $"{items.Count} unwatched · made by you" });
            if (!edits.Pinned.Contains(own.Key)) pinned.Add(own.Key);
        }

        // ---- Letterboxd lists, and the ones they've started ----
        var continued = new List<(Shelf Shelf, double Done)>();
        var overview = new List<Shelf>();
        if (!familiesOff.Contains("lists") || !familiesOff.Contains("continue"))
        {
            var matcher = new Charts.Matcher(titles);
            foreach (var list in input.Charts.Lists)
            {
                if (!IsListOn(list, s, edits)) continue;
                if (!input.Charts.Members.TryGetValue(list.File, out var members)) continue;
                // Series are found by IMDb id only: a list's TMDB ids are film ids
                var inLibrary = members
                    .Select(m => series ? (m.Imdb is null ? null : matcher.Find(m with { Tmdb = null })) : matcher.Find(m))
                    .Where(i => i is { } id && byId.ContainsKey(id)).Select(i => byId[i!.Value]).DistinctBy(t => t.ItemId).ToList();
                if (inLibrary.Count == 0) continue;
                var whole = inLibrary.Where(Allowed).Select(t => t.ItemId).ToList();
                if (whole.Count > 0 && !familiesOff.Contains("lists") && !hidden.Contains(ListKey(list.File)))
                    overview.Add(new Shelf(ListKey(list.File), ListTitle(list.Name), list.Section, 1, new())
                    { All = whole, Progress = $"{inLibrary.Count(t => IsWatched(t) && Allowed(t))}/{whole.Count}" });
                var unwatched = inLibrary.Where(t => !IsWatched(t) && Allowed(t)).ToList();
                var key = ListKey(list.File);
                var min = series ? 5 : MinTitles;
                var tags = new[] { list.Name };
                var note = $"{inLibrary.Count} of its {Math.Max(list.Total, members.Count)} in the library, {unwatched.Count} unwatched · {list.Section}";
                if (!familiesOff.Contains("lists") && !hidden.Contains(key) && unwatched.Count >= (forced.Contains(key) ? 1 : min))
                {
                    var items = list.Ranked ? unwatched.Take(Cap).Select(t => t.ItemId).ToList() : Sample(unwatched);
                    var fit = Fit(inLibrary);
                    var importance = ListImportance(list, inLibrary.Count) * fit;
                    note += $" · comes up {HowOften(importance)}{(fit >= 1.25 ? ", fits them" : "")}";
                    var weight = importance * MomentBoost(Array.Empty<string>(), list.Name);
                    shelves.Add(new Shelf(key, ListTitle(list.Name), "lists", Math.Round(weight, 2), items) { Note = note, All = whole });
                }
                // Started: a fifth or more seen (at least 5), and some left
                var seen = inLibrary.Count(IsWatched);
                var ckey = "continue:" + list.File;
                if (!familiesOff.Contains("continue") && !hidden.Contains(ckey) && seen >= 5 && seen * 5 >= inLibrary.Count && unwatched.Count >= 3)
                {
                    var rest = unwatched.Take(Cap).Select(t => t.ItemId).ToList();
                    continued.Add((new Shelf(ckey, "Continue: " + ListTitle(list.Name), "continue", 1.5, rest)
                    { Progress = $"{seen}/{inLibrary.Count}", Note = $"{seen} of {inLibrary.Count} watched", All = whole }, seen / (double)inLibrary.Count));
                }
            }
            foreach (var (shelf, _) in continued.OrderByDescending(c => c.Done).Take(4))
            {
                shelves.Add(shelf);
                personal.Add(shelf.Key);
            }
        }

        // ---- From their taste: directors they keep watching ----
        if (!familiesOff.Contains("personal") && !series)
        {
            var directors = input.History.Take(80).SelectMany(m => People(m.Director)).GroupBy(d => d, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() >= 2).OrderByDescending(g => g.Count()).Select(g => g.Key).Take(6);
            var taken = 0;
            foreach (var director in directors)
            {
                if (taken == 3) break;
                var members = open.Where(m => People(m.Director).Contains(director, StringComparer.OrdinalIgnoreCase)).ToList();
                if (Add("more:" + director.ToLowerInvariant(), "More from " + director, "personal", 1.5, members, Array.Empty<string>(), min: 3))
                {
                    personal.Add("more:" + director.ToLowerInvariant());
                    taken++;
                }
            }
        }

        // ---- Kinds: narrow ones alone, broad ones by mood and decade ----
        var subs = open.Where(m => m.IsClassified).SelectMany(m => (series ? m.SubcategorySet.Items.Concat(m.SeriesKindSet.Items) : m.SubcategorySet.Items).Select(t => (Tag: t, Title: m)))
            .GroupBy(x => x.Tag, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Tag: g.Key, Titles: g.Select(x => x.Title).DistinctBy(t => t.ItemId).ToList()))
            .OrderByDescending(g => g.Titles.Count).ToList();
        foreach (var (tag, members) in subs)
        {
            var weight = ClassificationVocabulary.NotTasteKinds.Contains(tag, StringComparer.OrdinalIgnoreCase) ? 0.3 : 1.0;
            // The time of year's own shelf already has it (Christmas)
            if (moments.Any(m => m.ShelfTitle is not null && m.Subcategories.Length == 1 && m.Subcategories[0].Equals(tag, StringComparison.OrdinalIgnoreCase))) continue;
            if (members.Count <= BigTag) Add("kind:" + tag, tag, "kind", weight, members, new[] { tag });
            if (members.Count < 40) continue;
            foreach (var mood in Top(members.SelectMany(m => m.MoodSet.Items).Where(md => !tag.Contains(md, StringComparison.OrdinalIgnoreCase)), 3))
            {
                var split = members.Where(m => m.MoodSet.Contains(mood)).ToList();
                Add($"kindmood:{tag}|{mood}", $"{Upper(mood)} {tag}", "kindmood", 0.8 * weight, split, new[] { tag, mood });
            }
            foreach (var decade in Top(members.Where(m => m.ReleaseYear is not null).Select(m => Decade(m.ReleaseYear!.Value)), 3))
            {
                var split = members.Where(m => m.ReleaseYear is { } y && Decade(y) == decade).ToList();
                Add($"kindera:{tag}|{decade}", $"{tag} from the {decade}", "kindera", 0.7 * weight, split, new[] { tag });
            }
        }

        // ---- Moods ----
        foreach (var mood in Top(open.SelectMany(m => m.MoodSet.Items), 40))
        {
            var members = open.Where(m => m.MoodSet.Contains(mood)).ToList();
            if (members.Count <= BigTag) { Add("mood:" + mood, $"{Upper(mood)} {noun}", "mood", 0.9, members, new[] { mood }); continue; }
            foreach (var decade in Top(members.Where(m => m.ReleaseYear is not null).Select(m => Decade(m.ReleaseYear!.Value)), 3))
                Add($"moodera:{mood}|{decade}", $"{Upper(mood)} {noun} from the {decade}", "mood", 0.7,
                    members.Where(m => m.ReleaseYear is { } y && Decade(y) == decade).ToList(), new[] { mood });
        }

        // ---- Occasions ----
        foreach (var (occasion, name) in new[] { ("date night", "For date night"), ("family", "Family night"), ("with friends", "With friends"), ("alone", "On your own") })
            Add("occasion:" + occasion, name, "occasion", 0.6, open.Where(m => m.OccasionList.Contains(occasion, StringComparer.OrdinalIgnoreCase)).ToList(), new[] { occasion });

        // ---- How it feels ----
        Add("feel:fast", "Fast-paced", "feel", 0.5, open.Where(m => m.Pacing == "fast").ToList(), new[] { "thrilling" });
        Add("feel:slow", "Slow burns", "feel", 0.5, open.Where(m => m.Pacing == "slow").ToList(), new[] { "contemplative" });
        Add("feel:happy", "Happy endings", "feel", 0.5, open.Where(m => m.Ending == "happy").ToList(), new[] { "feel-good" });
        Add("feel:bittersweet", "Bittersweet endings", "feel", 0.5, open.Where(m => m.Ending == "bittersweet").ToList(), new[] { "bittersweet" });
        if (!series)
        {
            Add("feel:short", "Under 95 minutes", "feel", 0.6, open.Where(m => m.Minutes is > 0 and < 95).ToList(), Array.Empty<string>());
            Add("feel:long", "Epics over 2½ hours", "feel", 0.4, open.Where(m => m.Minutes is >= 150).ToList(), new[] { "epic" });
        }
        else
        {
            Add("format:miniseries", "Miniseries", "format", 1.2, open.Where(m => m.Format == "miniseries").ToList(), Array.Empty<string>(), min: 8);
            Add("format:anthology", "Anthology series", "format", 0.6, open.Where(m => m.Format == "anthology").ToList(), Array.Empty<string>(), min: 8);
        }

        // ---- Where and when it's set ----
        foreach (var place in Top(open.Select(m => Place(m.SettingPlace)).Where(p => p is not null).Select(p => p!), 30))
            Add("place:" + place.ToLowerInvariant(), "Set in " + place, "place", 0.5, open.Where(m => Place(m.SettingPlace) == place).ToList(), new[] { place.ToLowerInvariant() });
        foreach (var era in Top(open.Select(m => Era(m.SettingEra)).Where(e => e is not null).Select(e => e!), 20))
            Add("setera:" + era, "Set in " + era, "place", 0.5, open.Where(m => Era(m.SettingEra) == era).ToList(), Array.Empty<string>());

        // ---- Countries (not the US: that's most of it) ----
        foreach (var country in Top(open.SelectMany(m => Countries(m.Countries)).Where(c => c != Us), 30))
        {
            var from = open.Where(m => Countries(m.Countries).Contains(country)).ToList();
            Add("country:" + country.ToLowerInvariant(), $"{Upper(noun)} from {CountryName(country)}", "country", 0.6 * Fit(from), from, Array.Empty<string>());
        }

        // ---- Based on ----
        foreach (var (basedOn, name) in new[] { ("true story", "True stories"), ("novel", "Based on novels"), ("comic", "From the comics"), ("play", "From the stage"), ("video game", "Based on video games"), ("remake", "Remakes") })
            Add("based:" + basedOn, name, "based", basedOn == "remake" ? 0.3 : 0.6, open.Where(m => m.BasedOn == basedOn).ToList(), Array.Empty<string>());

        // ---- Acclaim ----
        if (!series) Add("acclaim:oscars", "Oscar winners", "acclaim", 0.9, open.Where(m => m.OscarWins > 0).ToList(), new[] { "oscar" });
        Add("acclaim:letterboxd", series ? "Highest rated" : "Letterboxd's highest rated", "acclaim", 0.9,
            open.Where(m => series ? m.RealRating >= 8.2 : m.LbRating >= 3.9).ToList(), Array.Empty<string>());
        Add("acclaim:gems", "Hidden gems", "acclaim", 0.9,
            open.Where(m => m.RealRating >= 7.2 && (series ? m.Popularity is > 0 and < 30 : m.LbCount is > 0 and < 25000)).ToList(), Array.Empty<string>());

        // ---- Decades ----
        foreach (var decade in Top(open.Where(m => m.ReleaseYear is not null).Select(m => Decade(m.ReleaseYear!.Value)), 15))
            Add("decade:" + decade, "From the " + decade, "decade", 0.7, open.Where(m => m.ReleaseYear is { } y && Decade(y) == decade).ToList(), Array.Empty<string>());

        // ---- Directors ----
        if (!series)
            foreach (var director in Top(open.SelectMany(m => People(m.Director)), 40))
                Add("people:" + director.ToLowerInvariant(), "Directed by " + director, "people", 0.5,
                    open.Where(m => People(m.Director).Contains(director, StringComparer.OrdinalIgnoreCase)).ToList(), Array.Empty<string>(), min: 5);

        // ---- Their taste: shelves that match what they asked for come up as personal ones too ----
        if (brief is not null && !familiesOff.Contains("personal"))
            foreach (var shelf in shelves.Where(x => x.Family is "kind" or "kindmood" or "mood" && TasteBoost(x.Key.Split(':', '|').Skip(1)) > 1).OrderByDescending(x => x.Weight).Take(3))
                if (!personal.Contains(shelf.Key)) personal.Add(shelf.Key);

        // The admin's pins come first
        foreach (var key in edits.Pinned.AsEnumerable().Reverse())
            if (shelves.Any(x => x.Key == key)) { pinned.Remove(key); pinned.Insert(0, key); }

        // Too many of a family: the least likely go (never pinned, constant or personal ones)
        var keep = pinned.Concat(constant).Concat(personal).Concat(edits.Pinned).ToHashSet();
        var drop = shelves.Where(x => !keep.Contains(x.Key)).GroupBy(x => x.Family)
            .Where(g => FamilyCaps.TryGetValue(g.Key, out var cap) && g.Count() > cap)
            .SelectMany(g => g.OrderByDescending(x => x.Weight).ThenByDescending(x => x.Items.Count).Skip(FamilyCaps[g.Key]))
            .Select(x => x.Key).ToHashSet();
        shelves.RemoveAll(x => drop.Contains(x.Key));
        return new ShelfSet(shelves, pinned.Distinct().ToList(), constant, personal.Where(k => !pinned.Contains(k)).Distinct().ToList())
        { Lists = overview };
    }

    /// <summary>
    /// For each title (in the given order), the lists it's on, best place first: the TV shows
    /// them on the details screen. Lists: their names, one a line; per title "list.place" pairs
    /// (place 0 for lists that aren't ranked), comma-separated, titles separated by ";".
    /// </summary>
    public static (string Names, string On) OnLists(IReadOnlyList<MovieMetadata> titles, Charts.Data charts, ServerSettings s, int perTitle = 5)
    {
        var lists = charts.Lists.Where(l => IsListOn(l, s)).ToList();
        var matcher = new Charts.Matcher(titles);
        var on = new Dictionary<Guid, List<(int List, int Place, double Rank)>>();
        for (var li = 0; li < lists.Count; li++)
        {
            if (!charts.Members.TryGetValue(lists[li].File, out var members)) continue;
            var size = Math.Max(lists[li].Total, members.Count);
            foreach (var m in members)
                if (matcher.Find(m) is { } id)
                    (on.TryGetValue(id, out var l) ? l : on[id] = new()).Add((li, lists[li].Ranked ? m.Position : 0, lists[li].Ranked ? m.Position / (double)Math.Max(size, 1) : 2));
        }
        var used = new Dictionary<int, int>();
        var per = titles.Select(t => on.TryGetValue(t.ItemId, out var l)
            ? l.OrderBy(x => x.Rank).ThenBy(x => lists[x.List].Name).Take(perTitle).ToList() : null).ToList();
        foreach (var l in per.Where(l => l is not null)) foreach (var x in l!) used.TryAdd(x.List, used.Count);
        var names = used.OrderBy(u => u.Value).Select(u => ListTitle(lists[u.Key].Name).Replace('\n', ' '));
        var text = string.Join(";", per.Select(l => l is null ? "" : string.Join(",", l.Select(x => $"{used[x.List]}.{x.Place}"))));
        return (string.Join("\n", names), text);
    }

    /// <summary>
    /// The shelves as the TV reads them: one JSON string per kind, titles by number into "ids".
    /// "libs" and "lib": the libraries each title is in (numbers into libs, per title in the
    /// order of ids), so a library's page shows only its own (Jellyfin ignores parentId next to ids).
    /// </summary>
    public static string ToJson(ShelfSet set, Func<Guid, string?>? libraries = null)
    {
        var index = new Dictionary<Guid, int>();
        var ids = new System.Text.StringBuilder();
        int Number(Guid id)
        {
            if (index.TryGetValue(id, out var n)) return n;
            index[id] = index.Count;
            ids.Append(id.ToString("N"));
            return index.Count - 1;
        }
        var shelves = set.Shelves.Select(x => new Dictionary<string, object?>
        {
            ["k"] = x.Key, ["t"] = x.Title, ["f"] = x.Family, ["w"] = x.Weight,
            ["i"] = x.Items.Select(Number).ToArray(),
            ["o"] = x.Time, ["u"] = x.KeepWatched ? 1 : null, ["p"] = x.Progress,
            ["a"] = x.All.Count > 0 ? x.All.Select(Number).ToArray() : null,
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        // A list that is a shelf too has its order there already ("a" left out here)
        var shelfKeys = set.Shelves.Where(x => x.All.Count > 0).Select(x => x.Key).ToHashSet();
        var lists = set.Lists.Select(x => new Dictionary<string, object?>
        {
            ["k"] = x.Key, ["t"] = x.Title, ["s"] = x.Family, ["p"] = x.Progress,
            ["a"] = shelfKeys.Contains(x.Key) ? null : x.All.Select(Number).ToArray(),
        }.Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => kv.Value)).ToList();
        var libs = new List<string>();
        var lib = index.OrderBy(kv => kv.Value).Select(kv => string.Join(",",
            (libraries?.Invoke(kv.Key) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(l => Guid.TryParse(l, out var g) ? g.ToString("N") : null).Where(l => l is not null)
                .Select(l => { var n = libs.IndexOf(l!); if (n < 0) { libs.Add(l!); n = libs.Count - 1; } return n; })));
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["ids"] = ids.ToString(), ["pinned"] = set.Pinned, ["constant"] = set.Constant, ["personal"] = set.Personal, ["shelves"] = shelves,
            ["lists"] = lists, ["libs"] = libs, ["lib"] = string.Join(";", lib),
        });
    }

    /// <summary>
    /// One visit to a library page, as the TV picks it (PickyfinShelves.kt does the same): the
    /// pinned shelves, the constant ones (Popular this week), two of the personal ones, then
    /// shelves drawn by weight until there are 10 to 14. Lately shown shelves come up less, a
    /// visit has at most 3 Letterboxd lists and 2 of any other family, late evenings favour
    /// darker shelves and daytime lighter ones, and no two shelves of a family follow each other.
    /// </summary>
    public static List<Shelf> Visit(ShelfSet set, Random random, int hour, ISet<string>? recent = null)
    {
        recent ??= new HashSet<string>();
        var chosen = new List<Shelf>();
        var target = random.Next(10, 15);
        void Take(Shelf? s) { if (s is not null && s.Items.Count > 0 && !chosen.Contains(s)) chosen.Add(s); }
        foreach (var key in set.Pinned) Take(set.Find(key));
        foreach (var key in set.Constant) Take(set.Find(key));

        double Weight(Shelf s)
        {
            var w = s.Weight * (recent.Contains(s.Key) ? 0.25 : 1);
            var night = hour >= 21 || hour < 4;
            var day = hour >= 7 && hour < 18;
            if (s.Time == "n") w *= night ? 1.5 : day ? 0.7 : 1;
            if (s.Time == "d") w *= day ? 1.3 : night ? 0.7 : 1;
            return w;
        }
        Shelf? Draw(IEnumerable<Shelf> from)
        {
            var list = from.Where(s => s.Items.Count > 0 && !chosen.Contains(s)).ToList();
            var total = list.Sum(Weight);
            if (total <= 0) return null;
            var r = random.NextDouble() * total;
            foreach (var s in list) { r -= Weight(s); if (r <= 0) return s; }
            return list[^1];
        }
        for (var i = 0; i < 2; i++) Take(Draw(set.Personal.Select(set.Find).Where(s => s is not null)!));
        var head = chosen.Count;

        bool Fits(Shelf s) => chosen.Count(c => c.Family == s.Family) < (s.Family == "lists" ? 3 : 2);
        while (chosen.Count < target && Draw(set.Shelves.Where(Fits)) is { } next) Take(next);

        // Families apart: after the fixed top, never two of a family in a row where it can be helped
        var rest = chosen.Skip(head).ToList();
        var ordered = chosen.Take(head).ToList();
        while (rest.Count > 0)
        {
            var last = ordered.Count > 0 ? ordered[^1].Family : null;
            // The family with the most left goes first, so none is left to sit next to itself
            var pick = rest.Where(s => s.Family != last).OrderByDescending(s => rest.Count(r => r.Family == s.Family)).FirstOrDefault() ?? rest[0];
            ordered.Add(pick);
            rest.Remove(pick);
        }
        return ordered;
    }

    // ---------- helpers ----------

    private static string Identity(MovieMetadata m) =>
        !string.IsNullOrWhiteSpace(m.ImdbId) ? m.ImdbId! : $"{m.Title.Trim().ToLowerInvariant()}|{m.ReleaseYear}";

    private static IEnumerable<string> Top(IEnumerable<string> values, int count) =>
        values.GroupBy(v => v, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() >= 3).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(count).Select(g => g.Key);

    public static string Decade(int year) => $"{year / 10 * 10}s";

    private static string Upper(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static IEnumerable<string> People(string? names) =>
        (names ?? "").Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<string> Countries(string? names) =>
        (names ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string CountryName(string country) => country switch
    {
        "United Kingdom" => "the UK",
        "United States of America" => "the US",
        "Soviet Union" => "the Soviet Union",
        "Netherlands" => "the Netherlands",
        "Czech Republic" => "the Czech Republic",
        "Korea, Republic of" or "South Korea" => "South Korea",
        _ => country,
    };

    private static readonly HashSet<string> NotPlaces = new(StringComparer.OrdinalIgnoreCase)
        { "global", "various", "various locations", "unspecified", "fictional", "worldwide", "United States", "America", "USA", "Europe" };

    /// <summary>Where it's set, as a shelf: a place with a name ("New York" is New York City).</summary>
    private static string? Place(string? place)
    {
        if (string.IsNullOrWhiteSpace(place) || NotPlaces.Contains(place.Trim())) return null;
        var p = place.Trim();
        if (p.Equals("New York", StringComparison.OrdinalIgnoreCase)) return "New York City";
        return p == "space" ? "space" : char.IsUpper(p[0]) ? p : null;
    }

    /// <summary>When it's set, as a shelf: a decade, a century or an age, not "present day".</summary>
    private static string? Era(string? era)
    {
        if (string.IsNullOrWhiteSpace(era)) return null;
        var e = era.Trim().ToLowerInvariant();
        if (e.Length == 5 && e.EndsWith('s') && int.TryParse(e[..4], out var decade) && decade % 10 == 0 && decade < DateTime.UtcNow.Year - 15) return "the " + e;
        if (e.EndsWith("century")) return "the " + e;
        return e switch { "medieval" or "middle ages" => "the Middle Ages", "ancient rome" => "ancient Rome", "ancient greece" => "ancient Greece", "near future" or "future" => "the future", "prehistoric" => "prehistoric times", _ => null };
    }

    private static double Gumbel(Random random) => -Math.Log(-Math.Log(Math.Clamp(random.NextDouble(), 1e-9, 1 - 1e-9)));

    /// <summary>The same for a person, kind and day (string hashes change between runs).</summary>
    private static int Seed(Guid user, string kind, DateOnly day)
    {
        unchecked
        {
            var h = (int)2166136261;
            foreach (var b in user.ToByteArray()) h = (h ^ b) * 16777619;
            foreach (var c in kind + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture)) h = (h ^ c) * 16777619;
            return h;
        }
    }
}
