using Pickyfin.Server.Letterboxd;
using Xunit;

public class LetterboxdTests
{
    [Fact]
    public void Feed_keeps_films_and_skips_lists()
    {
        const string xml = """
            <?xml version='1.0' encoding='utf-8'?>
            <rss version="2.0" xmlns:letterboxd="https://letterboxd.com" xmlns:tmdb="https://themoviedb.org"><channel>
              <item><title>Coward, 2026 - ★★★★</title>
                <letterboxd:watchedDate>2026-11-10</letterboxd:watchedDate>
                <letterboxd:filmTitle>Coward</letterboxd:filmTitle><letterboxd:filmYear>2026</letterboxd:filmYear>
                <letterboxd:memberRating>4.0</letterboxd:memberRating><tmdb:movieId>1437981</tmdb:movieId></item>
              <item><title>Unrated, 1999</title>
                <letterboxd:filmTitle>Unrated</letterboxd:filmTitle><letterboxd:filmYear>1999</letterboxd:filmYear></item>
              <item><title>My list of favourites</title><description>a list</description></item>
            </channel></rss>
            """;
        var films = LetterboxdSync.ParseFeed(xml, Guid.NewGuid());

        Assert.Equal(2, films.Count);
        Assert.Equal("Coward", films[0].Title);
        Assert.Equal(2026, films[0].Year);
        Assert.Equal(4.0, films[0].Rating);
        Assert.Equal(1437981, films[0].TmdbId);
        Assert.Equal(new DateTime(2026, 11, 10), films[0].Date!.Value.Date);
        Assert.Null(films[1].Rating);
    }

    [Fact]
    public void Csv_handles_quotes_commas_and_bom()
    {
        const string csv = "﻿Date,Name,Year,Letterboxd URI,Rating\r\n"
            + "2024-01-02,\"Crouching Tiger, Hidden Dragon\",2000,https://boxd.it/a,4.5\r\n"
            + "2024-02-03,\"The \"\"Burbs\"\"\",1989,https://boxd.it/b,3\n"
            + "2024-03-04,Amélie,2001,https://boxd.it/c,5\n";
        var rows = LetterboxdSync.Rows(csv);

        Assert.Equal(3, rows.Count);
        Assert.Equal("Crouching Tiger, Hidden Dragon", rows[0]["Name"]);
        Assert.Equal("2024-01-02", rows[0]["Date"]);
        Assert.Equal("The \"Burbs\"", rows[1]["Name"]);
        Assert.Equal("5", rows[2]["Rating"]);
    }

    [Theory]
    [InlineData("The Lord of the Rings: The Return of the King", "lord of the rings the return of the king")]
    [InlineData("Amélie", "amelie")]
    [InlineData("Fast & Furious", "fast and furious")]
    [InlineData("Fast and Furious", "fast and furious")]
    [InlineData("A Quiet Place", "quiet place")]
    [InlineData("Ψωμί για έναν Δραπέτη", "ψωμι για εναν δραπετη")]
    public void Titles_normalize_for_matching(string title, string expected) =>
        Assert.Equal(expected, LetterboxdSync.Normalize(title));

    [Theory]
    [InlineData("dave", "dave")]
    [InlineData(" @dave ", "dave")]
    [InlineData("https://letterboxd.com/dave/", "dave")]
    [InlineData("letterboxd.com/dave/films/diary", "dave")]
    [InlineData("", null)]
    public void Usernames_are_cleaned(string input, string? expected) =>
        Assert.Equal(expected, LetterboxdSync.CleanUsername(input));

    [Fact]
    public void Export_keeps_one_entry_per_film_across_its_files()
    {
        var files = new Dictionary<string, string>
        {
            ["watched.csv"] = "Date,Name,Year,Letterboxd URI\n2026-09-23,Zodiac,2007,https://boxd.it/film1\n2024-05-12,Coco,2017,https://boxd.it/film2\n",
            // diary.csv links the diary entry, not the film
            ["diary.csv"] = "Date,Name,Year,Letterboxd URI,Rating,Rewatch,Tags,Watched Date\n"
                + "2026-09-23,Zodiac,2007,https://boxd.it/entry1,4,,,2026-09-22\n"
                + "2024-01-08,Coco,2017,https://boxd.it/entry2,4,,,2024-01-07\n"
                + "2024-03-01,Coco,2017,https://boxd.it/entry3,,Yes,,2024-02-29\n",
            ["ratings.csv"] = "Date,Name,Year,Letterboxd URI,Rating\n2026-09-23,Zodiac,2007,https://boxd.it/film1,4\n2024-03-01,Coco,2017,https://boxd.it/film2,4.5\n",
            ["watchlist.csv"] = "Date,Name,Year,Letterboxd URI\n2026-12-01,Heat,1995,https://boxd.it/film3\n",
        };
        var (watched, watchlist) = LetterboxdSync.ParseExport(files);

        Assert.Equal(2, watched.Count);
        var zodiac = watched.Single(f => f.Title == "Zodiac");
        Assert.Equal(4.0, zodiac.Rating);
        Assert.Equal(new DateTime(2026, 9, 22), zodiac.Date!.Value.Date); // watched, not logged
        var coco = watched.Single(f => f.Title == "Coco");
        Assert.Equal(4.5, coco.Rating); // ratings.csv is the current rating
        Assert.Equal(new DateTime(2024, 2, 29), coco.Date!.Value.Date); // latest rewatch
        Assert.Equal("Heat", Assert.Single(watchlist).Title);
    }

    [Fact]
    public void Feed_and_export_entries_of_one_film_are_one()
    {
        var zodiac = Guid.NewGuid();
        var films = new List<Pickyfin.Server.Data.LetterboxdFilm>
        {
            new() { Kind = "watched", Source = "feed", Title = "Zodiac", Year = 2007, TmdbId = 1949, ItemId = zodiac, Rating = 4 },
            new() { Kind = "watched", Source = "export", Title = "Zodiac", Year = 2007, ItemId = zodiac, Rating = 4 },
            // not linked to the movie itself, but the same title and year as a linked entry
            new() { Kind = "watched", Source = "export", Title = "Zodiac", Year = 2007 },
            // not in the library
            new() { Kind = "watched", Source = "feed", Title = "Elite Squad", Year = 2007, TmdbId = 7347 },
            new() { Kind = "watched", Source = "export", Title = "Elite Squad", Year = 2007 },
            // a remake is another film
            new() { Kind = "watched", Source = "export", Title = "Zodiac", Year = 2030 },
        };

        var groups = LetterboxdSync.SameFilms(films);

        Assert.Equal(3, groups.Count);
        Assert.Equal(3, groups.Single(g => g.Key == zodiac.ToString()).Count());
    }
}
