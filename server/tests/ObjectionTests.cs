using System.Text.Json;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Library;
using Xunit;

public class ObjectionTests
{
    private static MovieMetadata M(string[] subs, string[] moods, string? issue) => new()
    {
        ItemId = Guid.NewGuid(), Title = "Made Up", IsClassified = true, Issue = issue,
        Subcategories = JsonSerializer.Serialize(subs), Moods = JsonSerializer.Serialize(moods),
    };

    [Fact]
    public void SwapTakesTheWrongTagsPlaceAndRemoveOnlyDropsIt()
    {
        var m = M(new[] { "Heist", "Slasher" }, new[] { "tense" }, "Second opinion: \"Heist\" doesn't fit; better: Crime Drama (No heist (at all); better: nothing)");
        var choices = Objection.Choices(m);
        Assert.Equal(new[] { "swap", "remove" }, choices.Select(c => c.Id));
        Assert.Equal(new[] { "Crime Drama", "Slasher" }, choices[0].Subcategories);
        Assert.Equal(new[] { "Slasher" }, choices[1].Subcategories);
        Assert.Equal(new[] { "tense" }, choices[0].Moods);
    }

    [Fact]
    public void ASuggestionItAlreadyHasLeavesOnlyRemove()
    {
        var m = M(new[] { "Monster Movie", "Supernatural Horror" }, new[] { "eerie" }, "Second opinion: \"Monster Movie\" doesn't fit; better: Supernatural Horror");
        var choice = Assert.Single(Objection.Choices(m));
        Assert.Equal("remove", choice.Id);
        Assert.Equal(new[] { "Supernatural Horror" }, choice.Subcategories);
    }

    [Fact]
    public void NeverLeavesATitleWithoutSubcategories()
    {
        Assert.Empty(Objection.Choices(M(new[] { "Heist" }, new[] { "tense" }, "Second opinion: \"Heist\" doesn't fit (No heist)")));
        Assert.Equal("swap", Assert.Single(Objection.Choices(M(new[] { "Heist" }, new[] { "tense" }, "Second opinion: \"Heist\" doesn't fit; better: Crime Drama"))).Id);
    }

    [Fact]
    public void ReplacementsNeverPushOutFittingTags()
    {
        var m = M(new[] { "Heist", "Slasher", "Western" }, new[] { "tense" }, "Second opinion: \"Slasher\", \"tense\" doesn't fit; better: Crime Drama, Neo-Noir, bleak");
        var swap = Objection.Choices(m)[0];
        Assert.Equal(new[] { "Heist", "Crime Drama", "Western" }, swap.Subcategories);
        Assert.Equal(new[] { "bleak" }, swap.Moods);
    }

    [Fact]
    public void EveryTagSurvivesTheIssueLine()
    {
        foreach (var tag in ClassificationVocabulary.Subcategories.Where(t => t != "Heist"))
        {
            var batch = new List<MovieMetadata> { M(new[] { "Heist" }, Array.Empty<string>(), null) };
            batch[0].Issue = SecondOpinion.Parse(JsonSerializer.Serialize(new { problems = new[] { new { Ref = "m1", Wrong = new[] { "Heist" }, Better = new[] { tag }, Why = "Because" } } }), batch)![batch[0]];
            Assert.Equal(new[] { tag }, Objection.Choices(batch[0])[0].Subcategories);
        }
    }

    [Fact]
    public void ALookupOnlyHelpsWhenTheDisagreementIsntFromWebText()
    {
        var m = M(new[] { "Heist", "Slasher" }, new[] { "tense" }, "Second opinion: \"Heist\" doesn't fit");
        Assert.True(Objection.LookupHelps(m));
        m.WebNotes = ""; Assert.True(Objection.LookupHelps(m));
        m.WebNotes = "found"; Assert.False(Objection.LookupHelps(m));
        m.Issue = "The AI gave no usable subcategory";
        Assert.True(Objection.LookupHelps(m));
        Assert.Empty(Objection.Choices(m));
    }

    [Fact]
    public void AFollowedTitleIsSettled()
    {
        var m = M(new[] { "Heist", "Slasher" }, new[] { "tense" }, "Second opinion: \"Heist\" doesn't fit");
        Objection.Apply(m, Objection.Choices(m)[0]);
        Assert.Equal(new[] { "Slasher" }, m.SubcategorySet.Items);
        Assert.Null(m.Issue);
        Assert.Equal("you", m.Trust);
        Assert.False(WebSweep.Wanted(m));
        Assert.False(Rescan.Eligible(m));
    }
}
