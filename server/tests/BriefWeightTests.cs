using Pickyfin.Server.Curation;
using Pickyfin.Server.Data.Models;
using Xunit;

namespace Pickyfin.Server.Tests;

/// <summary>Weighted tags, "less of", countries and languages, and the admin's own changes to what the AI read.</summary>
public class BriefWeightTests
{
    private static MovieMetadata Film(string sub, string moods = """["contemplative"]""", string? countries = null, string? language = null) => new()
    {
        ItemId = Guid.NewGuid(), IsClassified = true, Subcategories = $"""["{sub}"]""", Moods = moods, Countries = countries, OriginalLanguage = language,
    };

    // "Likes arthouse, German, Scandinavian, less action, more thinking"
    private static BriefProfile Brief() => new()
    {
        Subcategories = { "Arthouse", "Psychological Thriller" },
        Moods = { "contemplative", "tense" },
        Weights = new() { ["Arthouse"] = 3, ["Psychological Thriller"] = 1, ["contemplative"] = 3, ["tense"] = 1, ["Germany"] = 3, ["de"] = 3 },
        LessSubcategories = { "Action Thriller" },
        Countries = { "Germany", "Sweden" },
        Languages = { "de" },
    };

    [Fact]
    public void A_strong_tag_counts_more_than_a_guessed_one()
    {
        var brief = Brief();
        var arthouse = Film("Arthouse", """["contemplative"]""");
        var thriller = Film("Psychological Thriller", """["tense"]""");
        Assert.True(Curator.BriefScore(arthouse, brief) > Curator.BriefScore(thriller, brief) + 0.3);
    }

    [Fact]
    public void Equal_weights_score_as_before_weights_existed()
    {
        var brief = new BriefProfile { Subcategories = { "Arthouse" }, Moods = { "contemplative", "tense" } };
        var film = Film("Arthouse", """["contemplative","tense"]""");
        Assert.Equal(0.75, Curator.BriefScore(film, brief), 3); // 0.5 subcategory + 0.25 moods
    }

    [Fact]
    public void Country_and_language_lift_a_film()
    {
        var brief = Brief();
        var american = Film("Arthouse", countries: "United States of America", language: "en");
        var german = Film("Arthouse", countries: "Germany", language: "de");
        var swedishCoProduction = Film("Arthouse", countries: "France, Sweden", language: "fr");
        Assert.True(Curator.BriefScore(german, brief) > Curator.BriefScore(swedishCoProduction, brief));
        Assert.True(Curator.BriefScore(swedishCoProduction, brief) > Curator.BriefScore(american, brief));
    }

    [Fact]
    public void Less_lowers_but_does_not_rule_out()
    {
        var brief = Brief();
        var action = Film("Action Thriller", """["intense"]""");
        Assert.False(Curator.IsAvoided(action, brief));
        Assert.Equal(0.25, Curator.LessPenalty(action, brief), 3);
        Assert.Equal(0, Curator.LessPenalty(Film("Arthouse"), brief));
    }

    [Fact]
    public void Admin_changes_apply_on_top_and_can_be_undone()
    {
        var brief = Brief();
        Assert.True(brief.Adjust("Psychological Thriller", "off"));
        Assert.True(brief.Adjust("War", "less"));
        Assert.True(brief.Adjust("Sweden", "strong"));
        Assert.False(brief.Adjust("Sweden", "avoid")); // countries are only liked more or less
        Assert.False(brief.Adjust("Arthouse", "bogus"));

        var effective = brief.Effective();
        Assert.DoesNotContain("Psychological Thriller", effective.Subcategories);
        Assert.Contains("War", effective.LessSubcategories);
        Assert.Equal(BriefProfile.Strong, effective.WeightOf("Sweden"));
        // What the AI read is untouched
        Assert.Contains("Psychological Thriller", brief.Subcategories);

        Assert.True(brief.Adjust("Psychological Thriller", null));
        Assert.Contains("Psychological Thriller", brief.Effective().Subcategories);
        Assert.Equal(BriefProfile.Weak, brief.Effective().WeightOf("Psychological Thriller"));
    }

    [Fact]
    public void Changes_survive_a_round_trip_through_json()
    {
        var brief = Brief();
        brief.Adjust("Arthouse", "weak");
        var back = BriefProfile.FromJson(brief.ToJson())!;
        Assert.Equal(BriefProfile.Weak, back.Effective().WeightOf("Arthouse"));
    }

    [Fact]
    public void Regions_and_names_become_countries_and_codes()
    {
        Assert.Equal(new[] { "Sweden", "Denmark", "Norway" }, Origins.Countries("Scandinavian"));
        Assert.Equal(new[] { "United States of America" }, Origins.Countries("USA"));
        Assert.Equal(new[] { "Germany" }, Origins.Countries("german"));
        Assert.Equal("de", Origins.Language("German"));
        Assert.Equal("no", Origins.Language("nb"));
        Assert.Null(Origins.Language("Germany"));
    }

    [Fact]
    public void A_tag_is_only_one_thing()
    {
        var brief = new BriefProfile
        {
            Subcategories = { "Psychological Thriller" }, Moods = { "tense" },
            AvoidMoods = { "tense", "feel-good" }, LessSubcategories = { "Psychological Thriller", "War" }, AvoidSubcategories = { "War" },
            Weights = new() { ["Gone"] = 3 },
        };
        brief.Tidy();
        Assert.Equal(new[] { "feel-good" }, brief.AvoidMoods);
        Assert.Equal(new[] { "War" }, brief.LessSubcategories);
        Assert.Empty(brief.AvoidSubcategories);
        Assert.Empty(brief.Weights);
    }

    private static MovieMetadata Made(int year) => new() { ItemId = Guid.NewGuid(), IsClassified = true, Subcategories = """["Romantic Drama"]""", Moods = """["emotional"]""", ReleaseYear = year };

    [Fact]
    public void Newer_films_score_higher_when_newer_is_wanted()
    {
        var brief = new BriefProfile { Subcategories = { "Romantic Drama" }, Moods = { "emotional" }, Era = "newer" };
        var now = DateTime.UtcNow.Year;
        // The last 15 years count fully, then less, until 30 years
        Assert.Equal(Curator.BriefScore(Made(now - 1), brief), Curator.BriefScore(Made(now - 14), brief));
        Assert.True(Curator.BriefScore(Made(now - 14), brief) > Curator.BriefScore(Made(now - 22), brief));
        Assert.True(Curator.BriefScore(Made(now - 22), brief) > Curator.BriefScore(Made(now - 29), brief));
        // Anything older is ruled out: the 40s to 70s films never come up
        Assert.False(Curator.IsAvoided(Made(now - 29), brief));
        Assert.True(Curator.IsAvoided(Made(1975), brief));
        Assert.True(Curator.IsAvoided(Made(1948), brief));
        // Taking the chip off brings them back
        brief.Adjust("newer", "off");
        Assert.False(Curator.IsAvoided(Made(1948), brief.Effective()));
        // Without an era, when it was made doesn't matter
        var any = new BriefProfile { Subcategories = { "Romantic Drama" }, Moods = { "emotional" } };
        Assert.Equal(Curator.BriefScore(Made(now), any), Curator.BriefScore(Made(1975), any));
    }

    [Fact]
    public void A_period_fades_outside_its_years()
    {
        Assert.Equal(1, Eras.Fit("1980-1989", 1984, 2026));
        Assert.Equal(0.5, Eras.Fit("1980-1989", 1994, 2026), 3);
        Assert.Equal(0, Eras.Fit("1980-1989", 2010, 2026));
        Assert.Equal(1, Eras.Fit("older", 1960, 2026));
        Assert.Equal(0, Eras.Fit("older", 2015, 2026));
    }

    [Fact]
    public void Eras_are_read_in_several_forms()
    {
        Assert.Equal("newer", Eras.Normalize("Recent"));
        Assert.Equal("older", Eras.Normalize("classics"));
        Assert.Equal("1980-1989", Eras.Normalize("1980s"));
        Assert.Equal("1970-1985", Eras.Normalize("1970 – 1985"));
        Assert.Null(Eras.Normalize("Arthouse"));
    }

    [Fact]
    public void Year_limits_rule_films_out_and_can_be_taken_off()
    {
        var brief = new BriefProfile { Subcategories = { "Romantic Drama" }, MinYear = 2000 };
        Assert.True(Curator.IsAvoided(Made(1995), brief));
        Assert.False(Curator.IsAvoided(Made(2005), brief));
        Assert.False(brief.Adjust("min:2000", "strong"));
        Assert.True(brief.Adjust("min:2000", "off"));
        Assert.False(Curator.IsAvoided(Made(1995), brief.Effective()));
    }

    [Fact]
    public void The_era_can_be_weighed_or_removed()
    {
        var brief = new BriefProfile { Subcategories = { "Romantic Drama" }, Era = "newer" };
        Assert.True(brief.Adjust("newer", "strong"));
        Assert.Equal(BriefProfile.Strong, brief.Effective().WeightOf("newer"));
        Assert.True(brief.Adjust("newer", "off"));
        Assert.Null(brief.Effective().Era);
        Assert.False(brief.Adjust("newer", "avoid"));
    }
}
