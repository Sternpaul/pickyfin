using System.Text.Json;
using Pickyfin.Server;
using Pickyfin.Server.Curation;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Library;
using Xunit;

/// <summary>The shelves on the TV's library pages: what they're made of, the time of year, lists and the admin's changes.</summary>
[Collection("ServerSettings")]
public class ShelvesTests
{
    private static int _imdb = 1000;
    private static MovieMetadata Film(string title, int year, string subs, string moods = """["tense"]""", int? tmdb = null, double? lb = null, string kind = MovieMetadata.MovieKind, string? director = null) => new()
    {
        ItemId = Guid.NewGuid(), Title = title, ReleaseYear = year, Kind = kind, IsClassified = true,
        Subcategories = subs, Moods = moods, TmdbId = tmdb, ImdbId = $"tt{_imdb++}", LbRating = lb, Director = director,
    };

    /// <summary>20 heists, 200 dramas (too broad alone), 10 Christmas films, 3 slashers.</summary>
    private static List<MovieMetadata> Library()
    {
        var titles = new List<MovieMetadata>();
        for (var i = 0; i < 20; i++) titles.Add(Film($"Heist {i}", 1990 + i % 3, """["Heist"]""", tmdb: 100 + i, director: i < 6 ? "Ann Director" : null));
        for (var i = 0; i < 200; i++) titles.Add(Film($"Drama {i}", 1960 + i % 40, """["Family Drama"]""", i % 2 == 0 ? """["melancholic"]""" : """["heartwarming"]""", tmdb: 1000 + i));
        for (var i = 0; i < 10; i++) titles.Add(Film($"Xmas {i}", 2000 + i, """["Christmas"]""", """["cozy"]"""));
        for (var i = 0; i < 3; i++) titles.Add(Film($"Slasher {i}", 1980, """["Slasher"]""", """["chilling"]"""));
        return titles;
    }

    private static Charts.Data Lists(List<MovieMetadata> titles) => new()
    {
        // Popular: heists 5, 2, 9 and one not in the library
        Popular = new() { new(105, null, 1), new(102, null, 2), new(999999, null, 3), new(109, null, 4) },
        Lists = new()
        {
            new("top-heists.json", "Top 50 Heist Films", "By Genre & Style", 50, true, false),
            new("old-report.json", "2025 March", "Top Films Report", 25, true, false),
            new("adult.json", "Top 50 Adult Films", "Core Lists", 50, true, false),
        },
        Members = new()
        {
            // The heists in reverse order: the list's order is kept
            ["top-heists.json"] = Enumerable.Range(0, 20).Select(i => new Charts.Member(119 - i, null, i + 1)).ToList(),
            ["old-report.json"] = Enumerable.Range(0, 20).Select(i => new Charts.Member(100 + i, null, i + 1)).ToList(),
            ["adult.json"] = Enumerable.Range(0, 20).Select(i => new Charts.Member(1000 + i, null, i + 1)).ToList(),
        },
    };

    private static ShelfSet Build(List<MovieMetadata> titles, DateOnly day, ISet<Guid>? watched = null, UserShelves? edits = null, BriefProfile? brief = null, ServerSettings? s = null) =>
        Shelves.Build(new ShelfInput(MovieMetadata.MovieKind, titles, watched ?? new HashSet<Guid>(), brief, titles.Where(t => (watched ?? new HashSet<Guid>()).Contains(t.ItemId)).ToList(),
            new HashSet<Guid>(), Lists(titles), edits ?? new UserShelves(), day, Guid.Empty), s ?? new ServerSettings());

    private static readonly DateOnly June = new(2026, 6, 10), December = new(2026, 12, 20);

    [Fact]
    public void Popular_this_week_is_in_Letterboxd_order_with_watched_ones_kept()
    {
        var titles = Library();
        var watched = new HashSet<Guid> { titles[2].ItemId };
        var set = Build(titles, June, watched);
        var popular = set.Find("popular")!;
        Assert.Equal(new[] { "Heist 5", "Heist 2", "Heist 9" }, popular.Items.Select(i => titles.First(t => t.ItemId == i).Title));
        Assert.True(popular.KeepWatched);
        Assert.Equal(new[] { "popular" }, set.Constant);
    }

    [Fact]
    public void Narrow_kinds_get_a_shelf_broad_ones_are_split_and_small_ones_none()
    {
        var set = Build(Library(), June);
        Assert.NotNull(set.Find("kind:Heist"));
        Assert.Null(set.Find("kind:Family Drama"));           // 200: too broad alone
        Assert.NotNull(set.Find("kindmood:Family Drama|melancholic"));
        Assert.Contains(set.Shelves, s => s.Key.StartsWith("kindera:Family Drama|"));
        Assert.Null(set.Find("kind:Slasher"));               // 3: too few
        Assert.All(set.Shelves, s => Assert.True(s.Items.Count <= Shelves.Cap));
    }

    [Fact]
    public void Watched_titles_leave_shelves()
    {
        var titles = Library();
        var heists = titles.Where(t => t.Title.StartsWith("Heist")).ToList();
        var set = Build(titles, June, heists.Take(10).Select(t => t.ItemId).ToHashSet());
        Assert.Null(set.Find("kind:Heist"));                 // 10 left: fewer than 12
    }

    [Fact]
    public void Christmas_is_pinned_in_Advent_and_gone_in_June()
    {
        var titles = Library();
        var december = Build(titles, December);
        Assert.Equal("moment:christmas", december.Pinned.First());
        Assert.Equal(10, december.Find("moment:christmas")!.Items.Count);
        Assert.Null(december.Find("kind:Christmas"));        // the moment's shelf has them already
        Assert.Null(Build(titles, June).Find("moment:christmas"));
        Assert.Contains(Moments.Active(June, new ServerSettings()), m => m.Key == "summer");
    }

    [Fact]
    public void Holidays_fall_on_the_right_days()
    {
        Assert.Equal(new DateOnly(2026, 11, 29), Moments.FirstAdvent(2026));
        Assert.Equal(new DateOnly(2027, 11, 28), Moments.FirstAdvent(2027));
        Assert.Equal(new DateOnly(2026, 4, 5), Moments.Easter(2026));
        Assert.Equal(new DateOnly(2027, 3, 28), Moments.Easter(2027));
        var s = new ServerSettings();
        Assert.Contains(Moments.Active(new DateOnly(2027, 2, 10), s), m => m.Key == "karneval"); // Ash Wednesday 2027
        Assert.DoesNotContain(Moments.Active(new DateOnly(2027, 2, 11), s), m => m.Key == "karneval");
        Assert.Contains(Moments.Active(new DateOnly(2026, 10, 31), s), m => m.Key == "halloween" && m.Pinned);
        Assert.Contains(Moments.Active(new DateOnly(2027, 2, 15), s), m => m.Key == "berlinale");
        s.MomentsOff = new() { "halloween" };
        Assert.DoesNotContain(Moments.Active(new DateOnly(2026, 10, 31), s), m => m.Key == "halloween");
        var own = Moments.Custom(new DateOnly(2026, 12, 30), "Winter cinema; 12-28; 01-05; Christmas, cozy, snow").Single();
        Assert.Equal(new[] { "Christmas" }, own.Subcategories);
        Assert.Equal(new[] { "cozy" }, own.Moods);
        Assert.Equal(new[] { "snow" }, own.Keywords);
        Assert.Empty(Moments.Custom(new DateOnly(2026, 6, 1), "Winter cinema; 12-28; 01-05; cozy"));
    }

    [Fact]
    public void Lists_keep_their_order_and_reports_and_adult_lists_are_off_unless_switched_on()
    {
        var titles = Library();
        var set = Build(titles, June);
        var list = set.Find("list:top-heists.json")!;
        Assert.Equal(new[] { "Heist 19", "Heist 18", "Heist 17" }, list.Items.Take(3).Select(i => titles.First(t => t.ItemId == i).Title));
        Assert.Null(set.Find("list:old-report.json"));       // monthly report: off
        Assert.Null(set.Find("list:adult.json"));            // adult: off

        var s = new ServerSettings { ListsOn = new() { "old-report.json" } };
        Assert.NotNull(Build(titles, June, s: s).Find("list:old-report.json"));
        var forOne = Build(titles, June, edits: new UserShelves { ListsOn = new() { "adult.json" } });
        Assert.NotNull(forOne.Find("list:adult.json"));
        var hidden = Build(titles, June, edits: new UserShelves { Hidden = new() { "list:top-heists.json" } });
        Assert.Null(hidden.Find("list:top-heists.json"));
    }

    [Fact]
    public void A_started_list_becomes_continue_with_progress()
    {
        var titles = Library();
        // The list's first 8 (heists 19…12) watched: 8 of 20
        var watched = Enumerable.Range(12, 8).Select(i => titles.First(t => t.Title == $"Heist {i}").ItemId).ToHashSet();
        var set = Build(titles, June, watched);
        var go = set.Find("continue:top-heists.json")!;
        Assert.Equal("8/20", go.Progress);
        Assert.Equal("Heist 11", titles.First(t => t.ItemId == go.Items[0]).Title);
        // "See all": the whole list in its order, watched ones too
        Assert.Equal(20, go.All.Count);
        Assert.Equal("Heist 19", titles.First(t => t.ItemId == go.All[0]).Title);
        Assert.Equal(go.All, set.Find("list:top-heists.json")!.All);
        // The Lists page: every list in the library, with how many are seen
        var overview = Assert.Single(set.Lists, l => l.Key == "list:top-heists.json");
        Assert.Equal("8/20", overview.Progress);
        Assert.Equal(go.All, overview.All);
        Assert.Contains("continue:top-heists.json", set.Personal);
        // and "More from" the director they keep watching
        Assert.DoesNotContain(set.Shelves, s => s.Key.StartsWith("more:")); // Ann's films were 0–5, not watched
    }

    [Fact]
    public void The_admins_pins_come_first_and_hidden_families_go()
    {
        var titles = Library();
        var own = new OwnShelf { Key = "own:abc", Title = "For Sunday", Items = titles.Take(3).Select(t => t.ItemId).ToList() };
        var set = Build(titles, December, edits: new UserShelves
        {
            Pinned = new() { "kind:Heist" },
            Hidden = new() { "family:decade", "kindmood:Family Drama|melancholic" },
            Own = new() { own },
        });
        Assert.Equal(new[] { "kind:Heist", "moment:christmas", "own:abc" }, set.Pinned);
        Assert.DoesNotContain(set.Shelves, s => s.Family == "decade");
        Assert.Null(set.Find("kindmood:Family Drama|melancholic"));
        Assert.Equal(3, set.Find("own:abc")!.Items.Count);
    }

    [Fact]
    public void A_visit_has_10_to_14_shelves_pinned_first_few_lists_and_families_apart()
    {
        var titles = Library();
        var set = Build(titles, December);
        for (var seed = 0; seed < 30; seed++)
        {
            var visit = Shelves.Visit(set, new Random(seed), hour: 20);
            Assert.InRange(visit.Count, 10, 14);
            Assert.Equal("moment:christmas", visit[0].Key);
            Assert.Equal("popular", visit[1].Key);
            Assert.True(visit.Count(s => s.Family == "lists") <= 3);
            Assert.Equal(visit.Count, visit.Select(s => s.Key).Distinct().Count());
            Assert.All(visit.Zip(visit.Skip(1)), p => Assert.NotEqual(p.First.Family, p.Second.Family));
            Assert.All(visit.GroupBy(s => s.Family).Where(g => g.Key != "lists"), g => Assert.True(g.Count() <= 2 || g.Key is "moment"));
        }
    }

    [Fact]
    public void The_TV_gets_compact_json()
    {
        var titles = Library();
        var set = Build(titles, December);
        using var doc = JsonDocument.Parse(Shelves.ToJson(set));
        var root = doc.RootElement;
        var ids = root.GetProperty("ids").GetString()!;
        Assert.Equal(0, ids.Length % 32);
        var popular = root.GetProperty("shelves").EnumerateArray().First(s => s.GetProperty("k").GetString() == "popular");
        Assert.Equal(1, popular.GetProperty("u").GetInt32());
        Assert.False(popular.TryGetProperty("a", out _));
        Assert.Equal(JsonValueKind.Array, root.GetProperty("lists").ValueKind);
        var first = popular.GetProperty("i")[0].GetInt32();
        Assert.Equal(set.Find("popular")!.Items[0], Guid.ParseExact(ids.Substring(first * 32, 32), "N"));
        Assert.Equal("moment:christmas", root.GetProperty("pinned")[0].GetString());

        // Each title's libraries, so a library's page shows only its own
        var library = Guid.NewGuid();
        using var withLibs = JsonDocument.Parse(Shelves.ToJson(set, id => id == set.Find("popular")!.Items[0] ? library.ToString() : null));
        Assert.Equal(library.ToString("N"), withLibs.RootElement.GetProperty("libs")[0].GetString());
        var lib = withLibs.RootElement.GetProperty("lib").GetString()!.Split(';');
        Assert.Equal(ids.Length / 32, lib.Length);
        Assert.Equal("0", lib[first]);
        Assert.Equal(1, lib.Count(l => l.Length > 0));
    }

    [Fact]
    public void On_the_lists_names_each_title_s_lists_best_place_first()
    {
        var titles = Library();
        var (names, on) = Shelves.OnLists(titles, Lists(titles), new ServerSettings());
        Assert.Equal("Top Heist Films", names);           // the report and adult list are off
        var perTitle = on.Split(';');
        Assert.Equal(titles.Count, perTitle.Length);
        Assert.Equal("0.20", perTitle[0]);                    // Heist 0 is 20th
        Assert.Equal("", perTitle[25]);
    }

    [Theory]
    [InlineData("Top 100 German Films", "Top German Films")]
    [InlineData("Top 1,000 Films", "Top Films")]
    [InlineData("Top 250 Films of the 1970s", "Top Films of the 1970s")]
    [InlineData("Top 50 Most Obsessively Rewatched Horror Films", "Most Obsessively Rewatched Horror Films")]
    [InlineData("Top 100 Best Picture Oscar Nominees with the Most Fans", "Best Picture Oscar Nominees with the Most Fans")]
    [InlineData("2024 Top 50", "Top Films of 2024")]
    [InlineData("2010s Top 250", "2010s Top 250")]
    [InlineData("1001 Movies You Must See Before You Die", "1001 Movies You Must See Before You Die")]
    [InlineData("IMDb Top 250", "IMDb Top 250")]
    public void Top_lists_lose_their_number(string name, string title) => Assert.Equal(title, Shelves.ListTitle(name));

    [Fact]
    public void Lists_from_where_they_like_films_come_up_more()
    {
        var titles = Library();
        foreach (var t in titles) (t.Countries, t.OriginalLanguage) = t.Title.StartsWith("Heist") ? ("Germany", "de") : ("United States of America", "en");
        double Weight(BriefProfile? brief = null, string? language = null, string? country = null, bool seen = false) =>
            Shelves.Build(new ShelfInput(MovieMetadata.MovieKind, titles, new HashSet<Guid>(), brief, seen ? titles.Take(6).ToList() : new List<MovieMetadata>(),
                new HashSet<Guid>(), Lists(titles), new UserShelves(), June, Guid.Empty) { Language = language, Country = country }, new ServerSettings())
            .Find("list:top-heists.json")!.Weight;
        var plain = Weight();
        var home = Weight(country: "Germany");
        var named = Weight(new BriefProfile { Countries = { "Germany" }, Weights = { ["Germany"] = 3 } });
        Assert.True(home > plain * 1.2);
        Assert.True(Weight(language: "de") > home);
        Assert.True(Weight(seen: true) > plain * 1.2);
        Assert.True(named > home * 1.3);
        Assert.Equal(plain, Weight(language: "en", country: "United States of America"));
        Assert.True(Weight(new BriefProfile { LessSubcategories = { "Heist" } }) < plain);
    }

    [Theory]
    [InlineData("ger", "de")]
    [InlineData("deu", "de")]
    [InlineData("de", "de")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Jellyfins_language_codes_are_read(string? code, string? language) => Assert.Equal(language, Origins.LanguageOfCode(code));

    [Fact]
    public void Known_and_complete_lists_matter_more()
    {
        double Of(string name, string section, int inLibrary) => Shelves.ListImportance(new("x.json", name, section, 100, true, false), inLibrary);
        Assert.True(Of("IMDb Top 250", "Famous Community Lists", 80) > Of("Sigma movies", "Famous Community Lists", 80));
        Assert.True(Of("Top 100 German Films", "By Country & Region", 90) > Of("Top 100 Greek Films", "By Country & Region", 15));
        Assert.True(Of("Top 100 Greek Films", "By Country & Region", 15) > Of("Top 100 Films with the Most Fans by Free Members", "Most Fans Lists", 15));
        Assert.Equal("rarely", Shelves.HowOften(Of("Something", "A new section", 5)));
    }

    [Fact]
    public void ListsJson_GivesNamesSectionsRankedAndKind()
    {
        var lists = Charts.ParseIndex("""
            [{"name":"Top 100 Danish Films","section":"By Country & Region","json":"top-100-danish-films.json","size":100,"ranked":true,"type":"films"},
             {"name":"Top 250 Miniseries","section":"Core Lists","json":"top-250-miniseries.json","size":250,"ranked":true,"type":"series"},
             {"name":"1001 Movies You Must See Before You Die","section":"Famous Community Lists","json":"1001-movies.json","size":1001,"ranked":false,"type":"films"}]
            """);
        Assert.Equal(new Charts.ListInfo("top-100-danish-films.json", "Top 100 Danish Films", "By Country & Region", 100, true, false), lists["top-100-danish-films.json"]);
        Assert.True(lists["top-250-miniseries.json"].Series);
        Assert.False(lists["1001-movies.json"].Ranked);

        // On by default: lists about watchlists. Off: someone's own watchlist, adult films
        var settings = new Pickyfin.Server.ServerSettings();
        Assert.True(Shelves.IsListOn(new("top-100-films-on-the-most-watchlists.json", "Top 100 Films on the Most Watchlists", "Miscellaneous", 100, true, false), settings));
        Assert.False(Shelves.IsListOn(new("someone-watchlist.json", "Someone Watchlist", "Other", 80, false, false), settings));
        Assert.False(Shelves.IsListOn(new("top-50-adult-films.json", "Top 50 Adult Films", "Core Lists", 50, true, false), settings));
    }

    [Fact]
    public void The_lists_directory_is_read_for_names_and_sections()
    {
        const string md = """
            | List Name | Status | JSON Endpoint | Total Items | Last Scraped |
            | :--- | :--- | :--- | :--- | :--- |
            | **Core Lists** | | | | |
            | [Top 250 Documentary Films](https://boxd.it/1R3EO) | Daily Sync 🟢 | [RAW](https://raw.githubusercontent.com/x/y/master/public/top-250-documentary-films.json) | 250 | 2026-12-20 |
            | **By Country & Region** | | | | |
            | [Top 100 German Films](https://boxd.it/a) | Daily Sync 🟢 | [RAW](https://raw.githubusercontent.com/x/y/master/public/top-100-german-films.json) | 100 | 2026-12-20 |
            """;
        var lists = Charts.ParseDirectory(md);
        Assert.Equal(("Top 250 Documentary Films", "Core Lists", 250), lists["top-250-documentary-films.json"]);
        Assert.Equal(("Top 100 German Films", "By Country & Region", 100), lists["top-100-german-films.json"]);
        Assert.True(Charts.IsRanked("Top 100 German Films"));
        Assert.False(Charts.IsRanked("1001 Movies You Must See Before You Die"));
        Assert.Equal("Top 100 German Films", Charts.NameFromFile("top-100-german-films.json"));
    }
}
