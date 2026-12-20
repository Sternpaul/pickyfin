using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pickyfin.Server;

public enum AIProviderType
{
    GoogleAI,
    OpenRouter,
    OpenAI,
    Anthropic,
}

/// <summary>
/// Everything the admin can change on the settings page, stored as JSON in the data
/// folder. The Jellyfin address and API key can also come from the environment
/// (JELLYFIN_URL, JELLYFIN_API_KEY), which then wins over the stored values.
/// </summary>
public sealed class ServerSettings
{
    public string JellyfinUrl { get; set; } = "";
    public string JellyfinApiKey { get; set; } = "";

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public AIProviderType AIProvider { get; set; } = AIProviderType.OpenRouter;
    public string ApiKey { get; set; } = "";
    /// <summary>NVIDIA NIM (build.nvidia.com): its models can sit in the same orders as OpenRouter's, written "nim:owner/model".</summary>
    public string NimApiKey { get; set; } = "";
    /// <summary>
    /// Only free use, never a cent (the default): OpenRouter's paid models are skipped and every
    /// source stops before its free allowance ends (see Ai/FreeCaps). Off: anything goes.
    /// </summary>
    public bool FreeOnly { get; set; } = true;
    /// <summary>More sources of embedding models, each optional: Cloudflare Workers AI (account id + token), Gemini, Jina, Voyage.</summary>
    public string CloudflareAccountId { get; set; } = "";
    public string CloudflareApiToken { get; set; } = "";
    public string GeminiApiKey { get; set; } = "";
    public string JinaApiKey { get; set; } = "";
    public string VoyageApiKey { get; set; } = "";
    /// <summary>Mistral: paid only (normal runs with "Free only" off, and manual runs).</summary>
    public string MistralApiKey { get; set; } = "";
    /// <summary>Some AI key is set: the provider's, or (with OpenRouter) an NVIDIA key for "nim:" models.</summary>
    [JsonIgnore] public bool HasAiKey => !string.IsNullOrWhiteSpace(ApiKey) || (AIProvider == AIProviderType.OpenRouter && !string.IsNullOrWhiteSpace(NimApiKey));
    public string ClassificationModel { get; set; } = "google/gemini-2.5-flash";
    /// <summary>Model that picks the recommendations; it reads the brief, so a strong model pays off.</summary>
    public string ChatModel { get; set; } = "google/gemini-2.5-flash";
    public string CustomEndpoint { get; set; } = "";
    public string TmdbApiKey { get; set; } = "";
    /// <summary>OMDb (omdbapi.com) key for real Rotten Tomatoes, Metacritic and IMDb scores. Empty = off.</summary>
    public string OmdbApiKey { get; set; } = "";
    /// <summary>OMDb requests per day (the free key allows 1,000).</summary>
    public int OmdbPerDay { get; set; } = 1000;
    /// <summary>Read Letterboxd ratings and reviews from a letterboxd-collector service.</summary>
    public bool LetterboxdOn { get; set; } = true;
    /// <summary>The collector's address; empty = http://letterboxd-collector:8098 (same Docker stack).</summary>
    public string LetterboxdUrl { get; set; } = "";
    /// <summary>The collector's API_TOKEN, when it has one.</summary>
    public string LetterboxdToken { get; set; } = "";
    /// <summary>Hours between reads of the collector; the TV app downloads the ratings as often.</summary>
    public int LetterboxdHours { get; set; } = 6;

    // ---- Shelves on the TV's library pages ----

    /// <summary>The TV app's library pages show Pickyfin's shelves (the TV falls back to Jellyfin's page when off).</summary>
    public bool ShelvesOn { get; set; } = true;
    /// <summary>
    /// The letterboxd-lists service: Letterboxd lists as JSON (TMDB ids), with a film index
    /// (public/film-index/) and the popular-this-week list. Read once a day.
    /// </summary>
    public string ListsUrl { get; set; } = "https://raw.githubusercontent.com/Sternpaul/letterboxd-lists/master";
    /// <summary>Kinds of shelves switched off everywhere (Shelves.Families keys).</summary>
    public List<string> ShelfFamiliesOff { get; set; } = new();
    /// <summary>List sections (as the lists service names them) that make no shelves unless a list is switched on by itself.</summary>
    public List<string> ListSectionsOff { get; set; } = new(Curation.Shelves.DefaultSectionsOff);
    /// <summary>Lists (file names) switched off, and on (in a section that is off).</summary>
    public List<string> ListsOff { get; set; } = new();
    public List<string> ListsOn { get; set; } = new();
    /// <summary>Moments (Curation.Moments keys) switched off.</summary>
    public List<string> MomentsOff { get; set; } = new();
    /// <summary>Moments of your own, one a line: "Name; MM-DD; MM-DD; tag, tag" (subcategories, moods, occasions or keywords).</summary>
    public string CustomMoments { get; set; } = "";
    public bool ReclassifyOutdatedMovies { get; set; }

    // ---- checking the AI's work ----
    /// <summary>A second model reviews every movie's tags and flags what looks wrong.</summary>
    public bool CheckEnabled { get; set; }
    public string CheckModel { get; set; } = "nvidia/nemotron-3.5-super-vl:free";

    /// <summary>
    /// OpenRouter: the models to try, in order, for describing films and for the second opinion.
    /// Each gets three tries before the next. Empty = the single model above plus the defaults.
    /// The first entry is also kept in ClassificationModel / CheckModel.
    /// </summary>
    public List<string> ClassificationModels { get; set; } = new();
    public List<string> CheckModels { get; set; } = new();
    /// <summary>True: follow OpenRouter's most used free models this week instead of the lists above.</summary>
    public bool ClassificationModelsAuto { get; set; } = true;
    public bool CheckModelsAuto { get; set; } = true;
    /// <summary>Step 3, describing again after a web lookup. Auto = the same order as describing.</summary>
    public List<string> LookupModels { get; set; } = new();
    public bool LookupModelsAuto { get; set; } = true;
    /// <summary>Step 4: re-check every film (fresh lookup, described again) every this many months. 0 = off.</summary>
    public int RescanMonths { get; set; }
    /// <summary>A title new to Pickyfin is re-checked this many days after it was first described, then joins the normal schedule. 0: no early re-check.</summary>
    public int FirstRecheckDays { get; set; } = 30;
    /// <summary>A re-check pass started by hand: every film re-checked before this time is due again.</summary>
    public DateTime? RescanPassStarted { get; set; }
    /// <summary>How many films "describe every film again" queued, for the progress on Status.</summary>
    public int RedoDescribeTotal { get; set; }

    /// <summary>Free models to fall back on until an order is set on the AI page.</summary>
    public static readonly string[] DefaultFreeModels =
    {
        "google/gemma-4-31b-it:free",
        "nvidia/nemotron-3.5-super-vl:free",
        "nvidia/nemotron-3-ultra-550b-a55b:free",
        "google/gemma-4-26b-a4b-it:free",
    };

    public static List<string> Chain(List<string> order, string single) =>
        order.Count > 0 ? order.ToList()
        : new[] { single }.Concat(DefaultFreeModels).Where(m => !string.IsNullOrWhiteSpace(m)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    /// <summary>Exa web search: finds facts about films the AI doesn't know, then they're tagged again.</summary>
    public string ExaApiKey { get; set; } = "";
    /// <summary>Which web search step 3 uses: "exa" or "parallel" (Parallel's MCP server, free without a key).</summary>
    public string WebSearchProvider { get; set; } = "exa";
    /// <summary>Each search engine on or off; null = from the older single choice above. Both on: each lookup asks both.</summary>
    public bool? UseExa { get; set; }
    public bool? UseParallel { get; set; }
    /// <summary>Parallel spending stops for the month at this many dollars (only with a key; without one it's free).</summary>
    public double ParallelBudget { get; set; } = 5;
    /// <summary>With both engines on: "both" (ask both, combine the pages), "exa-first" or "parallel-first"
    /// (the other one only when the first fails, finds nothing or has reached its monthly limit).</summary>
    public string WebSearchOrder { get; set; } = "both";
    /// <summary>The web search engines in order, each with its switch and allowance (see SearchEngines.For).</summary>
    public List<Library.SearchEngineSetting> SearchEngines { get; set; } = new();
    /// <summary>How many engines answer each lookup (1–3): the first ones in the order that still have allowance left.</summary>
    public int SearchPerLookup { get; set; } = 1;
    /// <summary>Add the film's Wikipedia article to every lookup, on top of the engines' turn.</summary>
    public bool WikipediaAlways { get; set; } = true;
    public string LinkupApiKey { get; set; } = "";
    public string TavilyApiKey { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public bool ExaOn => (UseExa ?? WebSearchProvider == "exa") && !string.IsNullOrWhiteSpace(ExaApiKey);
    [System.Text.Json.Serialization.JsonIgnore] public bool ParallelOn => UseParallel ?? WebSearchProvider == "parallel";
    /// <summary>Optional: higher rate limits on Parallel, billed to the Parallel account ($5 free a month with a card on file).</summary>
    public string ParallelApiKey { get; set; } = "";
    /// <summary>With a Parallel key: "fast" ($0.001 a lookup) or "advanced" ($0.005, more thorough). Without a key it's always fast.</summary>
    public string ParallelMode { get; set; } = "advanced";
    public bool WebLookupAuto { get; set; } = true;
    /// <summary>Exa spending stops for the month at this many dollars.</summary>
    public double WebLookupBudget { get; set; } = 9;
    /// <summary>Slowly look up the whole library: this many films a day (0 = off).</summary>
    public int WebLookupsPerDay { get; set; }

    /// <summary>Libraries whose movies are never recommended (and not classified).</summary>
    public List<Guid> ExcludedLibraries { get; set; } = new();
    /// <summary>"Because You Watched …" rows per user, 0 to 2.</summary>
    public int BecauseRows { get; set; } = 2;
    /// <summary>"Because You Watched" rows, 0..100 (50 default): same director/lead actors, uncommon country, nearby years.</summary>
    public int BecausePeople { get; set; } = 50;
    public int BecauseCountry { get; set; } = 50;
    public int BecauseEra { get; set; } = 50;

    public bool IsLibraryExcluded(string? libraries) =>
        ExcludedLibraries.Count > 0 && !string.IsNullOrEmpty(libraries)
        && libraries.Split(',', StringSplitOptions.RemoveEmptyEntries).All(id => Guid.TryParse(id, out var g) && ExcludedLibraries.Contains(g));

    /// <summary>Picks are refreshed at least this often, and also soon after a user finishes something.</summary>
    public int RefreshHours { get; set; } = 24;
    public int PicksPerRow { get; set; } = 20;
    // ---- tuning: what gets picked ----
    /// <summary>0 = follow watch history, 100 = follow the description.</summary>
    public int BriefWeight { get; set; } = 65;
    /// <summary>Matching by meaning on or off.</summary>
    public bool MeaningOn { get; set; } = true;
    /// <summary>Embedding models to try, in order. Every film uses the first one that works.</summary>
    public List<string> EmbeddingModels { get; set; } = new();
    /// <summary>True: the free embedding models most used on OpenRouter this week.</summary>
    public bool EmbeddingModelsAuto { get; set; } = true;
    /// <summary>0 = tags only, 100 = meaning only, when comparing films and descriptions.</summary>
    public int MeaningWeight { get; set; } = 70;
    /// <summary>Which scoring the saved values are for; 2 = meaning spread out, 70% by default (2026-11). Missing in older files: 0.</summary>
    public int ScoringVersion { get; set; }
    /// <summary>0 = safe, well-known picks, 100 = lesser-known discoveries.</summary>
    public int Discovery { get; set; } = 40;
    /// <summary>How much the series someone watches count toward their taste in films: 0 = not at all, 50 = default, 100 = like films.</summary>
    public int SeriesWeight { get; set; } = 50;
    /// <summary>Series get rows of their own ("Series for you", "Because You Watched" a series). Off = series only count as taste.</summary>
    public bool SeriesRecommendations { get; set; } = true;
    /// <summary>How much the films someone watches count toward their taste in series: 0 = not at all, 50 = default, 100 = like series.</summary>
    public int FilmsForSeriesWeight { get; set; } = 50;
    /// <summary>"low", "medium" or "high": how mixed the genres are.</summary>
    public string Variety { get; set; } = "medium";
    /// <summary>"off", "some" or "lots": push movies added in the last 30 days.</summary>
    public string NewArrivals { get; set; } = "some";
    /// <summary>"low", "medium" or "high": how strongly last time's picks move down.</summary>
    public string Rotation { get; set; } = "medium";
    /// <summary>Skip films whose audience rating is below this (0 = off).</summary>
    public double MinRating { get; set; }

    /// <summary>Candidates the AI chooses from per user.</summary>
    public int ShortlistSize { get; set; } = 150;

    // ---- storage ----

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly object Gate = new();
    private static string _path = "settings.json";

    public static ServerSettings Current { get; private set; } = new();

    public static void Load(string dataDirectory)
    {
        _path = Path.Combine(dataDirectory, "settings.json");
        lock (Gate)
        {
            var settings = File.Exists(_path)
                ? JsonSerializer.Deserialize<ServerSettings>(File.ReadAllText(_path), JsonOptions) ?? new()
                : new ServerSettings();
            settings.ApplyEnvironment();
            // Meaning was held back before (capped, flat at the top) and 50% was the default: an
            // untouched 50 becomes the new default 70 once. Any other value is the admin's own choice.
            if (Upgrade(settings) && File.Exists(_path))
                {
                    var temp = _path + ".tmp";
                    File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
                    File.Move(temp, _path, overwrite: true);
                }
            Current = settings;
        }
    }

    /// <summary>Brings saved values from an older scoring up to date; true when something changed.</summary>
    internal static bool Upgrade(ServerSettings settings)
    {
        if (settings.ScoringVersion >= 2) return false;
        if (settings.MeaningWeight == 50) settings.MeaningWeight = 70;
        settings.ScoringVersion = 2;
        return true;
    }

    public static void Save(ServerSettings settings)
    {
        lock (Gate)
        {
            settings.ApplyEnvironment();
            var temp = _path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(temp, _path, overwrite: true);
            Current = settings;
        }
    }

    /// <summary>Values from the environment are fixed and can't be changed on the page.</summary>
    [JsonIgnore] public bool JellyfinFromEnvironment => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("JELLYFIN_URL"));

    private void ApplyEnvironment()
    {
        var url = Environment.GetEnvironmentVariable("JELLYFIN_URL");
        var key = Environment.GetEnvironmentVariable("JELLYFIN_API_KEY");
        if (!string.IsNullOrWhiteSpace(url)) JellyfinUrl = url;
        if (!string.IsNullOrWhiteSpace(key)) JellyfinApiKey = key;
        JellyfinUrl = JellyfinUrl.Trim().TrimEnd('/');
    }

    public ServerSettings Clone() => JsonSerializer.Deserialize<ServerSettings>(JsonSerializer.Serialize(this, JsonOptions), JsonOptions)!;
}
