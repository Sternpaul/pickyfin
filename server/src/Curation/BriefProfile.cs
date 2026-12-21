using System.Text.Json;
using System.Text.RegularExpressions;
using Pickyfin.Server.Ai;
using Pickyfin.Server.Library;

namespace Pickyfin.Server.Curation;

/// <summary>A brief, translated into the same fixed vocabulary the movies are tagged with.</summary>
public sealed class BriefProfile
{
    public List<string> Subcategories { get; set; } = new();
    public List<string> Moods { get; set; } = new();
    public List<string> Themes { get; set; } = new();
    public List<string> Keywords { get; set; } = new();
    public List<string> AvoidSubcategories { get; set; } = new();
    public List<string> AvoidMoods { get; set; } = new();
    /// <summary>Content notes to leave out entirely ("nothing too gory" → gore).</summary>
    public List<string> AvoidContent { get; set; } = new();
    /// <summary>Longest running time they want, in minutes ("nothing over two hours" → 120). Null = any.</summary>
    public int? MaxMinutes { get; set; }
    public List<string> Pacing { get; set; } = new();
    public List<string> Occasions { get; set; } = new();
    public List<string> AvoidEndings { get; set; } = new();
    /// <summary>They like award winners (Oscars).</summary>
    public bool Awarded { get; set; }
    /// <summary>Kinds of TV they like and dislike (sitcoms, procedurals…); null = read before series existed, read again.</summary>
    public List<string>? SeriesKinds { get; set; }
    public List<string>? AvoidSeriesKinds { get; set; }
    /// <summary>What they want to watch, in one or two plain sentences, positives only (for matching by meaning).</summary>
    public string? LookingFor { get; set; }

    /// <summary>"Less action": these lower a film's score but don't rule it out (unlike the Avoid lists).</summary>
    public List<string> LessSubcategories { get; set; } = new();
    public List<string> LessMoods { get; set; } = new();
    /// <summary>Countries they like films from, as Jellyfin names them ("Germany", "Sweden").</summary>
    public List<string> Countries { get; set; } = new();
    /// <summary>Original languages they like, ISO 639-1 ("de", "sv").</summary>
    public List<string> Languages { get; set; } = new();
    /// <summary>How much each liked tag, country and language counts: 3 strong, 2 normal, 1 weak. Missing = 2.</summary>
    public Dictionary<string, int> Weights { get; set; } = new();
    /// <summary>
    /// The admin's own changes, tag → strong, normal, weak, less, avoid or off. Kept apart from what
    /// the AI read, so they survive the description being read again and can be undone.
    /// </summary>
    public Dictionary<string, string> Adjusted { get; set; } = new();
    /// <summary>When the films they like were made: "newer", "older" or a period ("1980-1989"). Null = any time.</summary>
    public string? Era { get; set; }
    /// <summary>Years they rule out ("nothing before 2000" → MinYear 2000). Null = no limit.</summary>
    public int? MinYear { get; set; }
    public int? MaxYear { get; set; }
    /// <summary>Profiles read before weights, "less", countries and eras existed are read once more.</summary>
    public int Version { get; set; }
    public const int CurrentVersion = 3;

    public bool IsEmpty => Subcategories.Count == 0 && Moods.Count == 0 && Themes.Count == 0 && Keywords.Count == 0
        && Countries.Count == 0 && Languages.Count == 0 && Era is null;

    public const int Strong = 3, Normal = 2, Weak = 1;
    public static readonly string[] States = { "strong", "normal", "weak", "less", "avoid", "off" };

    public int WeightOf(string tag) =>
        Weights.FirstOrDefault(w => w.Key.Equals(tag, StringComparison.OrdinalIgnoreCase)) is { Key: not null } hit ? Math.Clamp(hit.Value, Weak, Strong) : Normal;

    /// <summary>The heaviest weight among the likes: weights count relative to it, so an all-normal profile scores as before.</summary>
    public int TopWeight => Liked().Select(WeightOf).DefaultIfEmpty(Normal).Max();

    private IEnumerable<string> Liked() =>
        Subcategories.Concat(Moods).Concat(Countries).Concat(Languages).Concat(Era is null ? Array.Empty<string>() : new[] { Era });

    public static BriefProfile? FromJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<BriefProfile>(json); }
        catch (JsonException) { return null; }
    }

    public string ToJson() => JsonSerializer.Serialize(this);

    private enum Kind { Subcategory, Mood, Country, Language, Era, Limit }

    private static (Kind Kind, string Tag)? Classify(string tag)
    {
        if (Eras.Limit(tag) is { } limit) return (Kind.Limit, limit);
        if (Eras.Normalize(tag) is { } era) return (Kind.Era, era);
        if (ClassificationVocabulary.CanonicalSubcategory(tag) is { } s) return (Kind.Subcategory, s);
        if (ClassificationVocabulary.CanonicalMood(tag) is { } m) return (Kind.Mood, m);
        if (Origins.Language(tag) is { } l && (tag.Length <= 3 || tag.StartsWith("in ", StringComparison.OrdinalIgnoreCase))) return (Kind.Language, l);
        return Origins.Country(tag) is { } c ? (Kind.Country, c) : null;
    }

    /// <summary>What the AI read with the admin's changes on top; this is what picks use.</summary>
    public BriefProfile Effective()
    {
        var p = FromJson(ToJson())!;
        foreach (var (raw, state) in Adjusted)
        {
            if (Classify(raw) is not { } found) continue;
            var (kind, tag) = found;
            var same = StringComparer.OrdinalIgnoreCase;
            if (kind == Kind.Limit)
            {
                // A year limit can only be taken off
                if (state == "off") { if (tag.StartsWith("min:")) p.MinYear = null; else p.MaxYear = null; }
                continue;
            }
            if (kind == Kind.Era)
            {
                if (p.Era is not null) p.Weights.Remove(p.Era);
                p.Era = null;
                if (state is "strong" or "normal" or "weak")
                {
                    p.Era = tag;
                    p.Weights[tag] = state == "strong" ? Strong : state == "weak" ? Weak : Normal;
                }
                continue;
            }
            void Drop(List<string> list) => list.RemoveAll(t => same.Equals(t, tag));
            var (likes, less, avoid) = kind switch
            {
                Kind.Subcategory => (p.Subcategories, p.LessSubcategories, p.AvoidSubcategories),
                Kind.Mood => (p.Moods, p.LessMoods, p.AvoidMoods),
                Kind.Country => (p.Countries, null, null),
                _ => (p.Languages, (List<string>?)null, (List<string>?)null),
            };
            Drop(likes);
            if (less is not null) Drop(less);
            if (avoid is not null) Drop(avoid);
            foreach (var key in p.Weights.Keys.Where(k => same.Equals(k, tag)).ToList()) p.Weights.Remove(key);
            switch (state)
            {
                case "strong" or "normal" or "weak":
                    likes.Add(tag);
                    p.Weights[tag] = state == "strong" ? Strong : state == "weak" ? Weak : Normal;
                    break;
                case "less": less?.Add(tag); break;
                case "avoid": avoid?.Add(tag); break;
            }
        }
        return p;
    }

    /// <summary>Sets (or with null clears) the admin's change for one tag. False when the tag is unknown.</summary>
    public bool Adjust(string tag, string? state)
    {
        if (Classify(tag) is not { } found) return false;
        if (state is not null && !States.Contains(state)) return false;
        // Countries, languages and eras are only liked more or less, never avoided; a year limit is only taken off
        if (found.Kind is Kind.Country or Kind.Language or Kind.Era && state is "less" or "avoid") return false;
        if (found.Kind is Kind.Limit && state is not (null or "off")) return false;
        foreach (var key in Adjusted.Keys.Where(k => Classify(k)?.Tag.Equals(found.Tag, StringComparison.OrdinalIgnoreCase) == true).ToList())
            Adjusted.Remove(key);
        if (state is not null) Adjusted[found.Tag] = state;
        return true;
    }

    /// <summary>A tag can only be one thing: liked wins over "less", "less" over avoided, as the AI sometimes lists both.</summary>
    internal void Tidy()
    {
        var same = StringComparer.OrdinalIgnoreCase;
        LessSubcategories.RemoveAll(t => Subcategories.Contains(t, same));
        LessMoods.RemoveAll(t => Moods.Contains(t, same));
        AvoidSubcategories.RemoveAll(t => Subcategories.Contains(t, same) || LessSubcategories.Contains(t, same));
        AvoidMoods.RemoveAll(t => Moods.Contains(t, same) || LessMoods.Contains(t, same));
        var liked = Liked().ToHashSet(same);
        foreach (var key in Weights.Keys.Where(k => !liked.Contains(k)).ToList()) Weights.Remove(key);
    }
}

/// <summary>When films were made: "newer", "older", a period "1980-1989", and year limits "min:2000" / "max:1990".</summary>
public static class Eras
{
    public static string? Normalize(string? raw)
    {
        var text = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text)) return null;
        if (text is "newer" or "new" or "recent" or "newer films" or "modern") return "newer";
        if (text is "older" or "old" or "classic" or "classics" or "older films") return "older";
        var range = Regex.Match(text, @"^(?:made\s+)?(\d{4})\s*[-–]\s*(\d{4})$");
        if (range.Success && int.Parse(range.Groups[1].Value) is var from and >= 1900 && int.Parse(range.Groups[2].Value) is var to && to >= from && to <= 2100)
            return $"{from}-{to}";
        var decade = Regex.Match(text, @"^(\d{3})0s$");
        if (decade.Success) return $"{decade.Groups[1].Value}0-{decade.Groups[1].Value}9";
        return null;
    }

    public static string? Limit(string? raw)
    {
        var m = Regex.Match(raw?.Trim().ToLowerInvariant() ?? "", @"^(min|max):(\d{4})$");
        return m.Success ? $"{m.Groups[1].Value}:{m.Groups[2].Value}" : null;
    }

    /// <summary>"Newer" is the last 15 years in full, fading to nothing at 30; anything older is ruled out.</summary>
    public const int NewYears = 15, NewerCutoff = 30;

    /// <summary>A title too old for someone who wants newer films (only "newer" rules anything out).</summary>
    public static bool TooOld(string? era, int? year, int now) => era == "newer" && year is { } y && now - y > NewerCutoff;

    /// <summary>How well the year a title was made fits the era they like, 0..1.</summary>
    public static double Fit(string era, int? year, int now)
    {
        if (year is not { } y) return 0;
        var age = now - y;
        if (era == "newer") return Math.Clamp(1 - (age - NewYears) / (double)(NewerCutoff - NewYears), 0, 1);
        if (era == "older") return Math.Clamp((age - 20) / 20.0, 0, 1);      // from 20 years old, fully at 40
        var parts = era.Split('-');
        if (parts.Length != 2 || !int.TryParse(parts[0], out var from) || !int.TryParse(parts[1], out var to)) return 0;
        var outside = y < from ? from - y : y > to ? y - to : 0;
        return Math.Clamp(1 - outside / 10.0, 0, 1);                       // a period, fading over 10 years either side
    }
}

/// <summary>Countries and languages in the form the library has them: Jellyfin's country names, TMDB's language codes.</summary>
public static class Origins
{
    private static readonly Dictionary<string, string> CountryAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["usa"] = "United States of America", ["us"] = "United States of America", ["united states"] = "United States of America", ["america"] = "United States of America",
        ["uk"] = "United Kingdom", ["britain"] = "United Kingdom", ["great britain"] = "United Kingdom", ["england"] = "United Kingdom",
        ["south korea"] = "South Korea", ["korea"] = "South Korea", ["czechia"] = "Czech Republic", ["holland"] = "Netherlands",
        ["german"] = "Germany", ["french"] = "France", ["italian"] = "Italy", ["spanish"] = "Spain", ["swedish"] = "Sweden", ["danish"] = "Denmark",
        ["norwegian"] = "Norway", ["finnish"] = "Finland", ["icelandic"] = "Iceland", ["japanese"] = "Japan", ["korean"] = "South Korea",
        ["chinese"] = "China", ["polish"] = "Poland", ["greek"] = "Greece", ["austrian"] = "Austria", ["swiss"] = "Switzerland",
        ["dutch"] = "Netherlands", ["belgian"] = "Belgium", ["irish"] = "Ireland", ["british"] = "United Kingdom", ["american"] = "United States of America",
        ["romanian"] = "Romania", ["iranian"] = "Iran", ["turkish"] = "Turkey", ["mexican"] = "Mexico", ["brazilian"] = "Brazil", ["argentinian"] = "Argentina",
        ["indian"] = "India", ["russian"] = "Russia", ["hungarian"] = "Hungary", ["portuguese"] = "Portugal", ["canadian"] = "Canada", ["australian"] = "Australia",
    };

    /// <summary>Regions the AI might name, as the countries in them.</summary>
    private static readonly Dictionary<string, string[]> Regions = new(StringComparer.OrdinalIgnoreCase)
    {
        ["scandinavia"] = new[] { "Sweden", "Denmark", "Norway" },
        ["scandinavian"] = new[] { "Sweden", "Denmark", "Norway" },
        ["nordic"] = new[] { "Sweden", "Denmark", "Norway", "Finland", "Iceland" },
        ["nordic countries"] = new[] { "Sweden", "Denmark", "Norway", "Finland", "Iceland" },
        ["benelux"] = new[] { "Belgium", "Netherlands", "Luxembourg" },
    };

    private static readonly Dictionary<string, string> LanguageNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["german"] = "de", ["english"] = "en", ["french"] = "fr", ["italian"] = "it", ["spanish"] = "es", ["swedish"] = "sv", ["danish"] = "da",
        ["norwegian"] = "no", ["finnish"] = "fi", ["icelandic"] = "is", ["japanese"] = "ja", ["korean"] = "ko", ["chinese"] = "zh", ["mandarin"] = "zh",
        ["cantonese"] = "cn", ["polish"] = "pl", ["greek"] = "el", ["dutch"] = "nl", ["portuguese"] = "pt", ["russian"] = "ru", ["romanian"] = "ro",
        ["persian"] = "fa", ["farsi"] = "fa", ["turkish"] = "tr", ["hindi"] = "hi", ["hungarian"] = "hu", ["czech"] = "cs", ["arabic"] = "ar", ["hebrew"] = "he",
    };

    /// <summary>Jellyfin's three-letter language codes (both kinds: "ger" and "deu").</summary>
    private static readonly Dictionary<string, string> ThreeLetter = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ger"] = "de", ["deu"] = "de", ["eng"] = "en", ["fre"] = "fr", ["fra"] = "fr", ["ita"] = "it", ["spa"] = "es", ["swe"] = "sv", ["dan"] = "da",
        ["nor"] = "no", ["nob"] = "no", ["nno"] = "no", ["fin"] = "fi", ["ice"] = "is", ["isl"] = "is", ["jpn"] = "ja", ["kor"] = "ko", ["chi"] = "zh", ["zho"] = "zh",
        ["pol"] = "pl", ["gre"] = "el", ["ell"] = "el", ["dut"] = "nl", ["nld"] = "nl", ["por"] = "pt", ["rus"] = "ru", ["rum"] = "ro", ["ron"] = "ro",
        ["per"] = "fa", ["fas"] = "fa", ["tur"] = "tr", ["hin"] = "hi", ["hun"] = "hu", ["cze"] = "cs", ["ces"] = "cs", ["ara"] = "ar", ["heb"] = "he",
    };
    private static readonly Dictionary<string, string> CountryCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["DE"] = "Germany", ["AT"] = "Austria", ["CH"] = "Switzerland", ["US"] = "United States of America", ["GB"] = "United Kingdom", ["IE"] = "Ireland",
        ["FR"] = "France", ["IT"] = "Italy", ["ES"] = "Spain", ["PT"] = "Portugal", ["NL"] = "Netherlands", ["BE"] = "Belgium", ["SE"] = "Sweden",
        ["DK"] = "Denmark", ["NO"] = "Norway", ["FI"] = "Finland", ["IS"] = "Iceland", ["PL"] = "Poland", ["CZ"] = "Czech Republic", ["HU"] = "Hungary",
        ["GR"] = "Greece", ["RO"] = "Romania", ["TR"] = "Turkey", ["RU"] = "Russia", ["JP"] = "Japan", ["KR"] = "South Korea", ["CN"] = "China",
        ["IN"] = "India", ["IR"] = "Iran", ["CA"] = "Canada", ["AU"] = "Australia", ["NZ"] = "New Zealand", ["MX"] = "Mexico", ["BR"] = "Brazil", ["AR"] = "Argentina",
    };

    /// <summary>"ger", "deu" or "de" → "de"; null when unknown or not set.</summary>
    public static string? LanguageOfCode(string? code) =>
        code is not null && ThreeLetter.TryGetValue(code.Trim(), out var two) ? two : Language(code);
    /// <summary>"DE" → "Germany"; null when unknown or not set.</summary>
    public static string? CountryOfCode(string? code) => code is null ? null : CountryCodes.GetValueOrDefault(code.Trim());

    /// <summary>A country, or null; regions give several (see <see cref="Countries"/>).</summary>
    public static string? Country(string? raw)
    {
        var text = raw?.Trim();
        if (string.IsNullOrEmpty(text) || text.Length < 2 || Regions.ContainsKey(text)) return null;
        if (CountryAliases.TryGetValue(text, out var alias)) return alias;
        return string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => w is "of" or "and" or "the" ? w : char.ToUpperInvariant(w[0]) + w[1..]));
    }

    public static IEnumerable<string> Countries(string raw) =>
        Regions.TryGetValue(raw.Trim(), out var many) ? many : Country(raw) is { } one ? new[] { one } : Array.Empty<string>();

    /// <summary>A two-letter code; Norwegian's variants are one language here, as TMDB mixes them.</summary>
    public static string? Language(string? raw)
    {
        var text = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(text)) return null;
        if (text.StartsWith("in ")) text = text[3..].Trim();
        if (LanguageNames.TryGetValue(text, out var code)) return code;
        if (text.Length != 2 || !text.All(char.IsAsciiLetterLower)) return null;
        return text is "nb" or "nn" ? "no" : text;
    }
}

/// <summary>Asks the AI once per brief change to map the admin's words onto the vocabulary.</summary>
public sealed class BriefInterpreter
{
    private readonly AIProviderFactory _ai;
    private readonly ILogger<BriefInterpreter> _logger;

    public BriefInterpreter(AIProviderFactory ai, ILogger<BriefInterpreter> logger)
    {
        _ai = ai;
        _logger = logger;
    }

    private static string Quoted(IEnumerable<string> values) => string.Join(", ", values.Select(v => $"\"{v}\""));

    public async Task<BriefProfile> InterpretAsync(string brief, CancellationToken cancellationToken)
    {
        var system = "You translate a short description of a person's taste in films and TV series into tags for a recommendation engine. Output only JSON.";
        var prompt = $@"Description of the viewer, written by the person who runs the media server:
""""""
{brief}
""""""

Return a JSON object with:
- ""subcategories"": 3 to 8 values they would enjoy, ONLY from: {Quoted(ClassificationVocabulary.Subcategories)}
- ""moods"": 2 to 5 values they would enjoy, ONLY from: {Quoted(ClassificationVocabulary.Moods)}
- ""themes"": 3 to 8 short lowercase phrases describing subjects they like (free text)
- ""keywords"": up to 10 lowercase TMDB-style keywords (e.g. ""heist"", ""serial killer"", ""time travel"")
- ""weights"": an object giving every value in ""subcategories"", ""moods"", ""countries"", ""languages"" and the ""era"" a weight: 3 = named or plainly meant in the description (""arthouse"" → ""Arthouse"" is 3), 2 = clearly implied, 1 = your guess at related taste (""more thinking"" → ""Psychological Thriller"" is 1)
- ""avoidSubcategories"": values from the same subcategory list they rule out (""no musicals"", ""hates horror"") (may be empty)
- ""avoidMoods"": values from the same mood list they rule out (may be empty)
- ""lessSubcategories"": values from the same subcategory list they want less of but don't rule out (""less action"", ""not too much romance"") (may be empty)
- ""lessMoods"": values from the same mood list they want less of (may be empty)
- ""countries"": countries they like films from (may be empty), as English country names (""Germany"", ""South Korea"", ""United States of America""); a region becomes its countries (""Scandinavian"" → ""Sweden"", ""Denmark"", ""Norway"")
- ""era"": when the films they like were made, ONLY if the description says: ""newer"" (films from about the last 15 years), ""older"" (classics, old films) or a period of release years (""80s films"" → ""1980-1989""); else null
- ""minYear"" / ""maxYear"": release years they rule out, ONLY if the description does (""nothing before 2000"" → minYear 2000), else null
- ""languages"": original languages they like (may be empty), as ISO 639-1 codes (""German"" → ""de""; ""Scandinavian"" → ""sv"", ""da"", ""no"")
- ""avoidContent"": content they don't want to see (may be empty), ONLY from: {Quoted(ClassificationVocabulary.ContentNotes)}
- ""maxMinutes"": the longest running time they want, in minutes, ONLY if the description limits it (""nothing over two hours"" → 120), else null
- ""pacing"": pacing they prefer (may be empty), ONLY from: {Quoted(ClassificationVocabulary.Pacing)}
- ""occasions"": who they watch with (may be empty), ONLY from: {Quoted(ClassificationVocabulary.Occasions)}
- ""avoidEndings"": endings they don't want (may be empty), ONLY from: {Quoted(ClassificationVocabulary.Endings)}
- ""seriesKinds"": kinds of TV series they would enjoy (may be empty), ONLY from: {Quoted(ClassificationVocabulary.SeriesKinds)}
- ""avoidSeriesKinds"": kinds of TV series they clearly dislike (may be empty), from the same list
- ""awarded"": true if they like award winners or Oscar films, else false
- ""lookingFor"": one or two plain sentences describing the films and series they would love, only what they DO want (no negatives)
Where films come from (""German"", ""Scandinavian"", ""Korean cinema"") goes into ""countries"" and ""languages"", usually both. When films were made goes into ""era"". Places, settings in time and sources they like (""films set in Japan"", ""set in the 1970s"", ""based on true stories"") go into ""keywords"" as short lowercase words (""japan"", ""1970s"", ""true story"").
""Less X"" is a ""less"" value, never an avoid value: only what they rule out is avoided. Don't avoid or lessen a mood that the subcategories they like usually have (someone who likes psychological thrillers doesn't avoid ""tense"").

Output ONLY the JSON object.";

        string response;
        using (Activity.Begin("Reading a description: waiting for the AI"))
            response = await _ai.GetProvider().ChatAsync(prompt, system, cancellationToken);
        var json = ExtractJson(response) ?? throw new InvalidOperationException("The AI did not return JSON for the brief.");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var profile = new BriefProfile
        {
            Subcategories = Canonical(Strings(root, "subcategories"), ClassificationVocabulary.CanonicalSubcategory),
            Moods = Canonical(Strings(root, "moods"), ClassificationVocabulary.CanonicalMood),
            Themes = Strings(root, "themes").Select(t => t.ToLowerInvariant()).Distinct().ToList(),
            Keywords = Strings(root, "keywords").Select(t => t.ToLowerInvariant()).Distinct().ToList(),
            AvoidSubcategories = Canonical(Strings(root, "avoidSubcategories"), ClassificationVocabulary.CanonicalSubcategory),
            AvoidMoods = Canonical(Strings(root, "avoidMoods"), ClassificationVocabulary.CanonicalMood),
            AvoidContent = Canonical(Strings(root, "avoidContent"), ClassificationVocabulary.CanonicalContentNote),
            MaxMinutes = Value(root, "maxMinutes") is { ValueKind: JsonValueKind.Number } mm && mm.TryGetInt32(out var max) && max is >= 30 and <= 400 ? max : null,
            Pacing = Canonical(Strings(root, "pacing"), ClassificationVocabulary.CanonicalPacing),
            Occasions = Canonical(Strings(root, "occasions"), ClassificationVocabulary.CanonicalOccasion),
            AvoidEndings = Canonical(Strings(root, "avoidEndings"), ClassificationVocabulary.CanonicalEnding),
            Awarded = Value(root, "awarded") is { ValueKind: JsonValueKind.True },
            SeriesKinds = Canonical(Strings(root, "seriesKinds"), ClassificationVocabulary.CanonicalSeriesKind),
            AvoidSeriesKinds = Canonical(Strings(root, "avoidSeriesKinds"), ClassificationVocabulary.CanonicalSeriesKind),
            LookingFor = Value(root, "lookingFor") is { ValueKind: JsonValueKind.String } lf && lf.GetString()?.Trim() is { Length: > 0 } text ? (text.Length > 600 ? text[..600] : text) : "",
            LessSubcategories = Canonical(Strings(root, "lessSubcategories"), ClassificationVocabulary.CanonicalSubcategory),
            LessMoods = Canonical(Strings(root, "lessMoods"), ClassificationVocabulary.CanonicalMood),
            Countries = Strings(root, "countries").SelectMany(Origins.Countries).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Languages = Strings(root, "languages").Select(Origins.Language).Where(l => l is not null).Select(l => l!).Distinct().ToList(),
            Era = Value(root, "era") is { ValueKind: JsonValueKind.String } era ? Eras.Normalize(era.GetString()) : null,
            MinYear = Year(root, "minYear"),
            MaxYear = Year(root, "maxYear"),
            Version = BriefProfile.CurrentVersion,
        };
        profile.Weights = ReadWeights(root, profile);
        profile.Tidy();
        _logger.LogInformation("Brief understood as: {Subcategories} / moods {Moods}", string.Join(", ", profile.Subcategories), string.Join(", ", profile.Moods));
        return profile;
    }

    /// <summary>The AI's weights, matched to the canonical tags (a region's weight goes to each of its countries).</summary>
    private static Dictionary<string, int> ReadWeights(JsonElement root, BriefProfile profile)
    {
        var weights = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (Value(root, "weights") is not { ValueKind: JsonValueKind.Object } given) return weights;
        foreach (var property in given.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Number || !property.Value.TryGetDouble(out var raw)) continue;
            var weight = (int)Math.Clamp(Math.Round(raw), BriefProfile.Weak, BriefProfile.Strong);
            var name = property.Name;
            var tags = new[] { ClassificationVocabulary.CanonicalSubcategory(name), ClassificationVocabulary.CanonicalMood(name), Origins.Language(name), Eras.Normalize(name) }
                .Concat(Origins.Countries(name)).Where(t => t is not null).Select(t => t!);
            foreach (var tag in tags)
                if (profile.Subcategories.Concat(profile.Moods).Concat(profile.Countries).Concat(profile.Languages).Append(profile.Era ?? "").Contains(tag, StringComparer.OrdinalIgnoreCase))
                    weights[tag] = Math.Max(weight, weights.GetValueOrDefault(tag));
        }
        return weights;
    }

    private static int? Year(JsonElement root, string name) =>
        Value(root, name) is { ValueKind: JsonValueKind.Number } v && v.TryGetInt32(out var y) && y is >= 1900 and <= 2100 ? y : null;

    private static List<string> Canonical(IEnumerable<string> raw, Func<string?, string?> canonical) =>
        raw.Select(canonical).Where(v => v is not null).Select(v => v!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    private static JsonElement? Value(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return property.Value;
        return null;
    }

    private static IEnumerable<string> Strings(JsonElement root, string name)
    {
        foreach (var property in root.EnumerateObject())
        {
            if (!property.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || property.Value.ValueKind != JsonValueKind.Array) continue;
            foreach (var value in property.Value.EnumerateArray())
                if (value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString()))
                    yield return value.GetString()!.Trim();
        }
    }

    /// <summary>Finds the JSON object in a model's answer, with or without a code fence.</summary>
    public static string? ExtractJson(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var fenced = Regex.Match(text, @"```(?:json)?\s*([\s\S]*?)\s*```");
        if (fenced.Success) text = fenced.Groups[1].Value;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        return start >= 0 && end > start ? text[start..(end + 1)] : null;
    }
}
