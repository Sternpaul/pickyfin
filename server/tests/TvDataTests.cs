using Pickyfin.Server.Curation;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Library;
using Xunit;

/// <summary>The data the TV app reads from Jellyfin: related titles and scores per user.</summary>
[Collection("ServerSettings")]
public class TvDataTests
{
    private static MovieMetadata Film(string title, int year, string subs = """["Heist"]""", string moods = """["tense"]""", int? collection = null, string kind = MovieMetadata.MovieKind) => new()
    {
        ItemId = Guid.NewGuid(), Title = title, ReleaseYear = year, Kind = kind, IsClassified = true,
        Subcategories = subs, Moods = moods, CollectionId = collection,
    };

    private static List<MovieMetadata> Library()
    {
        var titles = new List<MovieMetadata>
        {
            Film("Heist 2", 2005, collection: 7),
            Film("Heist 1", 2001, collection: 7),
            Film("Heist 3", 2010, collection: 7),
            Film("Another Heist", 2003),
            Film("A Horror", 2003, """["Slasher"]""", """["chilling"]"""),
            Film("A Heist Series", 2003, kind: MovieMetadata.SeriesKind),
        };
        for (var i = 0; i < 25; i++) titles.Add(Film($"Filler {i}", 1950 + i, """["Musical"]""", """["playful"]"""));
        return titles;
    }

    private static Meaning.Snapshot Vectors(List<MovieMetadata> titles)
    {
        var random = new Random(3);
        var films = titles.ToDictionary(t => t.ItemId, _ => Meaning.Normalize(Enumerable.Range(0, 8).Select(_ => (float)random.NextDouble() - 0.5f).ToArray()));
        var series = titles.Where(t => t.IsSeries).Select(t => t.ItemId).ToHashSet();
        return new Meaning.Snapshot(1, new List<Meaning.Part> { new("m", films, new(), series) });
    }

    [Fact]
    public void Other_parts_of_a_film_series_come_first_in_release_order_then_the_closest()
    {
        var titles = Library();
        var lists = TvData.Compute(titles, titles.Count, Vectors(titles), 0.7, keep: 10);
        var second = lists[0].Select(j => titles[j].Title).ToList();
        Assert.Equal(new[] { "Heist 1", "Heist 3" }, second.Take(2));
        Assert.DoesNotContain("Heist 2", second);            // never itself
        Assert.DoesNotContain("A Heist Series", second);     // films for a film
        Assert.Equal(12, second.Count);                      // the series' other parts plus the 10 closest
        Assert.Empty(lists[5]);                              // the only series: nothing of its kind
    }

    [Fact]
    public void The_closest_are_ranked_as_on_the_admin_page()
    {
        var titles = Library();
        var snapshot = Vectors(titles);
        var engine = new SimilarityEngine { KeywordWeight = SimilarityEngine.StandardKeywordWeight };
        var source = titles[3]; // no film series of its own
        var expected = titles.Where(t => t != source && !t.IsSeries)
            .OrderByDescending(t => Meaning.Blend(engine.CalculateSimilarity(source, t), snapshot.Score(source.ItemId, t.ItemId), 0.7))
            .Take(8).Select(t => t.Title).ToList();
        var lists = TvData.Compute(titles, titles.Count, snapshot, 0.7, keep: 8);
        Assert.Equal(expected, lists[3].Select(j => titles[j].Title));
    }

    [Fact]
    public void Scores_from_one_title_are_the_same_as_one_at_a_time()
    {
        var titles = Library();
        var snapshot = Vectors(titles);
        var all = snapshot.ScoresFrom(titles[0].ItemId, series: false);
        foreach (var t in titles.Skip(1).Where(t => !t.IsSeries))
            Assert.Equal(snapshot.Score(titles[0].ItemId, t.ItemId)!.Value, all[t.ItemId], 9);
    }

    [Fact]
    public void A_ruled_out_title_is_left_out_unless_it_is_the_one_looked_at()
    {
        var titles = Library();
        var library = new TvData.Library("x", DateTime.UtcNow, titles, TvData.Compute(titles, titles.Count, Vectors(titles), 0.7, keep: 40));
        var horror = titles.FindIndex(t => t.Title == "A Horror");
        var brief = new BriefProfile { AvoidSubcategories = { "Slasher" } };

        static string[][] Related(Dictionary<string, string?> entry) =>
            entry["related"]!.Split(';').Select(g => g.Length == 0 ? Array.Empty<string>() : g.Split(',')).ToArray();

        var everyone = Related(TvData.Entry(library, null));
        var them = Related(TvData.Entry(library, brief));
        Assert.Contains(horror.ToString(), everyone[3]);
        Assert.DoesNotContain(horror.ToString(), them[3]);
        Assert.Equal(everyone[horror], them[horror]); // looking at the horror film itself: nothing left out
        Assert.All(them, g => Assert.True(g.Length <= TvData.RelatedPerTitle));
    }

    [Fact]
    public void The_entry_lists_every_title_once_with_its_scores()
    {
        var titles = Library();
        titles[0].LbRating = 3.87; titles[0].RtScore = 91;
        var rated = new MovieMetadata { ItemId = Guid.NewGuid(), Title = "Rated, not described", LbRating = 4.2 };
        titles.Add(rated);
        var library = new TvData.Library("x", DateTime.UtcNow, titles, TvData.Compute(titles, titles.Count - 1, Vectors(titles.Take(titles.Count - 1).ToList()), 0.7, keep: 5));
        var entry = TvData.Entry(library, null);

        Assert.Equal("1", entry["v"]);
        Assert.Equal(titles.Count * 32, entry["ids"]!.Length);
        Assert.Equal(rated.ItemId.ToString("N"), entry["ids"]![^32..]);
        Assert.Equal(titles.Count, entry["related"]!.Split(';').Length);
        Assert.Equal("", entry["related"]!.Split(';')[^1]);
        var lb = entry["lb"]!.Split(',');
        var rt = entry["rt"]!.Split(',');
        Assert.Equal(("39", "91"), (lb[0], rt[0]));
        Assert.Equal(("42", ""), (lb[^1], rt[^1]));
        Assert.Equal(("", ""), (lb[1], rt[1]));
    }
}
