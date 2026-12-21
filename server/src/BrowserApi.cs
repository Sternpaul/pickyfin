using System.Text.Json;
using Pickyfin.Server.Ai;
using Microsoft.EntityFrameworkCore;
using Pickyfin.Server.Curation;
using Pickyfin.Server.Data;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Jellyfin;
using Pickyfin.Server.Letterboxd;
using Pickyfin.Server.Library;
using Pickyfin.Server.Worker;

namespace Pickyfin.Server;

/// <summary>Endpoints behind the Movies page and each person's details.</summary>
public static class BrowserApi
{
    public sealed record MovieEdit(
        List<string>? Subcategories, List<string>? Moods, List<string>? Themes,
        string? NarrativeStyle, string? Accessibility, string? Intensity, int CriticalAcclaimScore,
        // Series only
        List<string>? SeriesKinds = null, string? Format = null);

    /// <param name="Choice">"swap" or "remove" (see Objection).</param>
    /// <param name="Lines">The issue as the page showed it, so nobody follows an objection they didn't see.</param>
    public sealed record FollowChoice(string Choice, List<string>? Lines);

    public sealed record LetterboxdSettings(bool Use, string? Username);

    /// <summary>A row as the admin left it: all movies in order, which of them they added, and which they took out.</summary>
    public sealed record RowEdit(List<Guid> Items, List<Guid>? Added, List<Guid>? Removed);
    public sealed record WatchedEntry(Guid ItemId, DateTime? Date);
    public sealed record WatchCounts(bool Counts);

    /// <summary>Lower case, no accents, punctuation as spaces: "Amélie" and "amelie", "Spider-Man" and "spider man" match.</summary>
    internal static string Fold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var c in text.Replace("&", " and ").Normalize(System.Text.NormalizationForm.FormD))
        {
            var cat = System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            else if (sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        return sb.ToString().Trim();
    }

    /// <summary>
    /// How well a movie matches a search, 0 = not at all. Every word has to be found in the
    /// title, year, director or cast; title matches rank above the rest.
    /// </summary>
    internal static int SearchRank(MovieMetadata m, string query)
    {
        var q = Fold(query);
        if (q.Length == 0) return 1;
        var title = Fold(m.Title);
        var titleTight = title.Replace(" ", "");
        var qTight = q.Replace(" ", "");
        if (title == q || titleTight == qTight) return 100;
        if (title.StartsWith(q) || titleTight.StartsWith(qTight)) return 80;
        var withoutArticle = System.Text.RegularExpressions.Regex.Replace(title, "^(the|a|an|der|die|das|le|la|les|el|o|i) ", "");
        if (withoutArticle.StartsWith(q)) return 75;
        var words = q.Split(' ');
        if (titleTight.Contains(qTight)) return 60;
        var all = $"{title} {m.ReleaseYear} {Fold(m.Director)} {Fold(m.Cast)}";
        if (words.All(w => title.Contains(w))) return 50;
        if (words.All(w => all.Contains(w))) return words.Any(w => title.Contains(w)) ? 30 : 20;
        return 0;
    }

    private static List<string> Tags(TagSet set) => set.Items.ToList();

    private static async Task<Dictionary<Guid, string>> LibraryNamesAsync(LibrarySync sync, JellyfinClient jellyfin, CancellationToken ct)
    {
        var libraries = sync.Libraries;
        if (libraries.Count == 0)
        {
            try { libraries = await jellyfin.GetLibrariesAsync(ct); }
            catch (Exception error) when (error is JellyfinException or HttpRequestException) { }
        }
        return libraries.ToDictionary(l => l.Id, l => l.Name);
    }

    private static object Summary(MovieMetadata m, Dictionary<Guid, string> libraryNames) => new
    {
        Id = m.ItemId,
        m.Title,
        Year = m.ReleaseYear,
        m.Kind,
        // A series' run instead of one year: "2008–2013", "2019–"
        Aired = m.IsSeries ? Ai.ClassificationPrompt.Aired(m) : null,
        Tagged = m.IsClassified,
        Edited = m.ManuallyEdited,
        Subcategories = Tags(m.SubcategorySet),
        Moods = Tags(m.MoodSet),
        Acclaim = Math.Round(m.Acclaim, 1),
        Libraries = (m.Libraries ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(id => Guid.TryParse(id, out var g) && libraryNames.TryGetValue(g, out var n) ? n : "?").ToList(),
        Excluded = ServerSettings.Current.IsLibraryExcluded(m.Libraries),
        HasIssue = m.Issue is not null,
        m.Trust,
    };

    private static object Detail(MovieMetadata m, Dictionary<Guid, string> libraryNames) => new
    {
        Summary = Summary(m, libraryNames),
        m.Plot,
        m.Director,
        m.Cast,
        Themes = Tags(m.ThemeSet),
        Keywords = Tags(m.KeywordSet),
        KeywordsFetched = m.Keywords is not null,
        m.NarrativeStyle,
        m.Accessibility,
        m.Intensity,
        m.CriticalAcclaimScore,
        m.CommunityRating,
        m.CriticRating,
        m.DateAdded,
        m.LastUpdated,
        Genres = m.GenreList,
        m.OriginalTitle,
        m.Countries,
        Issue = m.Issue?.Split('\n'),
        Choices = Objection.Choices(m),
        m.Checked,
        m.WebNotes,
        m.Verified,
        m.CriticsScore,
        m.AudienceScore,
        m.ScoreSource,
        m.RtScore,
        m.Metascore,
        m.ImdbRating,
        m.LbRating,
        m.LbCount,
        m.LbUrl,
        LbHistogram = m.LbHistogramCounts,
        LbReviews = m.LbReviewList,
        m.Minutes,
        m.Awards,
        m.CollectionName,
        m.Pacing,
        m.Ending,
        Occasions = m.OccasionList,
        ContentNotes = m.ContentNoteList,
        m.BasedOn,
        m.SettingEra,
        m.SettingPlace,
        // Series only
        m.Seasons,
        m.Episodes,
        m.Status,
        m.Network,
        m.Format,
        SeriesKinds = Tags(m.SeriesKindSet),
        m.LastWatched,
    };

    private static int _lookupAllRunning;
    // Which films "look up all" still has to do, and which it's on now (for the Issues page)
    private static readonly object LookupGate = new();
    private static HashSet<Guid> _lookupWaiting = new(), _lookupWorking = new();
    private static int _lookupDone, _lookupTotal;
    private static string? LookupState(Guid id)
    {
        lock (LookupGate) return _lookupWorking.Contains(id) ? "working" : _lookupWaiting.Contains(id) ? "waiting" : null;
    }

    public static void MapBrowserApi(this RouteGroupBuilder admin)
    {
        admin.MapGet("/vocabulary", () => Results.Ok(new
        {
            ClassificationVocabulary.Subcategories,
            ClassificationVocabulary.Moods,
            ClassificationVocabulary.NarrativeStyles,
            ClassificationVocabulary.Accessibility,
            ClassificationVocabulary.Intensity,
            ClassificationVocabulary.SeriesKinds,
            ClassificationVocabulary.Formats,
        }));

        // ---------- movies ----------

        // kind: "movie" (default), "series" or "all"
        admin.MapGet("/movies", async (string? q, string? state, Guid? library, string? tag, string? trust, string? sort, int? skip, int? take, string? kind, bool? idsOnly,
            MovieStore store, LibrarySync sync, JellyfinClient jellyfin, CancellationToken ct) =>
        {
            var names = await LibraryNamesAsync(sync, jellyfin, ct);
            IEnumerable<MovieMetadata> movies = kind switch
            {
                "series" => await store.GetAllSeriesAsync(ct),
                "all" => await store.GetAllTitlesAsync(ct),
                _ => await store.GetAllMoviesAsync(ct),
            };

            Dictionary<Guid, int>? rank = null;
            if (!string.IsNullOrWhiteSpace(q))
            {
                rank = movies.Select(m => (m.ItemId, Rank: SearchRank(m, q))).Where(x => x.Rank > 0).ToDictionary(x => x.ItemId, x => x.Rank);
                movies = movies.Where(m => rank.ContainsKey(m.ItemId));
            }
            movies = state switch
            {
                "tagged" => movies.Where(m => m.IsClassified),
                "untagged" => movies.Where(m => !m.IsClassified),
                "edited" => movies.Where(m => m.ManuallyEdited),
                "issues" => movies.Where(m => m.Issue is not null),
                _ => movies,
            };
            if (!string.IsNullOrEmpty(trust)) movies = movies.Where(m => m.Trust == trust);
            if (library is { } lib) movies = movies.Where(m => (m.Libraries ?? "").Contains(lib.ToString(), StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(tag))
                movies = movies.Where(m => m.SubcategorySet.Contains(tag) || m.MoodSet.Contains(tag) || m.ThemeSet.Contains(tag) || m.KeywordSet.Contains(tag));

            movies = sort switch
            {
                "added" => movies.OrderByDescending(m => m.DateAdded),
                "acclaim" => movies.OrderByDescending(m => m.Acclaim),
                "year" => movies.OrderByDescending(m => m.ReleaseYear),
                // A search shows the best matches first, the better known film on a tie
                _ when rank is not null => movies.OrderByDescending(m => rank[m.ItemId]).ThenByDescending(m => m.Popularity).ThenBy(m => m.Title, StringComparer.OrdinalIgnoreCase),
                _ => movies.OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase),
            };
            var list = movies.ToList();
            // every match's id, for "select all" before a manual run
            if (idsOnly == true) return Results.Ok(new { Total = list.Count, Ids = list.Select(m => m.ItemId) });
            return Results.Ok(new
            {
                Total = list.Count,
                Items = list.Skip(Math.Max(0, skip ?? 0)).Take(Math.Clamp(take ?? 60, 1, 200)).Select(m => Summary(m, names)),
            });
        });

        admin.MapGet("/movies/{id:guid}", async (Guid id, Database database, LibrarySync sync, JellyfinClient jellyfin, CancellationToken ct) =>
        {
            await using var db = database.Open();
            var movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.ItemId == id, ct);
            return movie is null ? Results.NotFound() : Results.Ok(Detail(movie, await LibraryNamesAsync(sync, jellyfin, ct)));
        });

        // The matrix page: every matched film on a map, and how far matching has got.
        // Films and series are two matrices (kind "movie" or "series"), each on its own map;
        // "all" puts both on one map (the scores stay per kind: a film ranked among films).
        admin.MapGet("/matrix", async (string? model, string? kind, Database database, Meaning meaning, CancellationToken ct) =>
        {
            var s = ServerSettings.Current;
            var snapshot = await meaning.SnapshotAsync(ct);
            // Every model has its own map; the page shows one at a time
            var part = snapshot.For(model);
            var wanted = kind is MovieMetadata.SeriesKind or "all" ? kind : MovieMetadata.MovieKind;
            List<MovieMetadata> films;
            await using (var db = database.Open())
                films = (await db.Movies.AsNoTracking().Where(m => m.IsClassified && (wanted == "all" || m.Kind == wanted)).ToListAsync(ct)).Where(m => !s.IsLibraryExcluded(m.Libraries)).ToList();
            var map = part?.Map(wanted) ?? new();
            var points = films.Where(f => map.ContainsKey(f.ItemId)).Select(f => new
            {
                Id = f.ItemId, f.Title, Year = f.ReleaseYear, f.Kind,
                X = Math.Round(map[f.ItemId].X, 4), Y = Math.Round(map[f.ItemId].Y, 4),
                Group = f.SubcategorySet.Items.FirstOrDefault() ?? "",
            }).ToList();
            return Results.Ok(new
            {
                On = Meaning.On(s),
                Kind = wanted,
                Model = part?.Model,
                Models = snapshot.Parts.Select(x => new { Id = x.Model, Name = Meaning.Short(x.Model), Source = Providers.Name(x.Model), Films = films.Count(f => x.Films.ContainsKey(f.ItemId)), All = x.Films.Count, x.Active }),
                Matched = points.Count,
                Films = films.Count,
                Weight = s.MeaningWeight,
                Points = points,
                All = films.OrderBy(f => f.Title).Select(f => new { Id = f.ItemId, f.Title, Year = f.ReleaseYear, f.Kind }),
            });
        });

        // Delete one model's matrix (the admin confirms on the page first)
        admin.MapDelete("/matrix/models", async (string model, Meaning meaning, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(model)) return Results.BadRequest();
            var (removed, takenOut, stillAutomatic) = await meaning.DeleteModelAsync(model, ct);
            return Results.Ok(new { Removed = removed, TakenOut = takenOut, StillAutomatic = stillAutomatic });
        });

        // The titles closest to this one, by tags and meaning together: one row of the "matrix".
        // kind: which titles to list ("movie", "series" or "all"); by default the same kind as this one.
        // A series' closest films are what it adds to someone's taste for film picks. With "all"
        // both kinds are in one list: each film ranked among films, each series among series.
        // mode: "mixed" (tags and meaning as set on Tuning, as picks use them), "meaning" (all models'
        // average, no tags) or "model" (one model only: the one on the map), to compare models
        admin.MapGet("/movies/{id:guid}/related", async (Guid id, string? kind, string? mode, string? model, Database database, Meaning meaning, CancellationToken ct) =>
        {
            var s = ServerSettings.Current;
            List<MovieMetadata> all;
            await using (var db = database.Open())
                all = await db.Movies.AsNoTracking().Where(m => m.IsClassified).ToListAsync(ct);
            var movie = all.FirstOrDefault(m => m.ItemId == id);
            if (movie is null) return Results.Ok(new { Meaning = false, Films = new List<object>() });
            var wanted = kind is MovieMetadata.MovieKind or MovieMetadata.SeriesKind or "all" ? kind : movie.Kind;
            var snapshot = await meaning.SnapshotAsync(ct);
            var weight = snapshot.Any ? Math.Clamp(s.MeaningWeight, 0, 100) / 100.0 : 0;
            var engine = new SimilarityEngine { KeywordWeight = SimilarityEngine.StandardKeywordWeight };
            var films = all.Where(m => m.ItemId != id && (wanted == "all" || m.Kind == wanted) && !s.IsLibraryExcluded(m.Libraries))
                .Select(m =>
                {
                    var tags = engine.CalculateSimilarity(movie, m);
                    var near = weight > 0 ? snapshot.Score(id, m.ItemId) : null;
                    double? score = mode switch
                    {
                        "meaning" => near,
                        "model" => snapshot.For(model)?.Rank(id, m.ItemId, brief: false),
                        _ => Meaning.Blend(tags, near, weight),
                    };
                    return (Movie: m, Tags: tags, Near: near, Score: score);
                })
                .Where(x => x.Score is not null)
                .OrderByDescending(x => x.Score).Take(12)
                .Select(x => (object)new
                {
                    x.Movie.ItemId, x.Movie.Title, x.Movie.ReleaseYear, x.Movie.Kind,
                    Score = (int)Math.Round(x.Score!.Value * 100), Tags = (int)Math.Round(x.Tags * 100),
                    Meaning = x.Near is { } near ? (int?)Math.Round(near * 100) : null,
                    // each model's own view, to see where they agree
                    By = weight > 0 ? snapshot.ScoreBy(id, x.Movie.ItemId).ToDictionary(b => Meaning.Short(b.Key), b => (int)Math.Round(b.Value * 100)) : new(),
                    Crowd = SimilarityEngine.CrowdLinked(movie, x.Movie),
                    Series = movie.CollectionId is { } c && x.Movie.CollectionId == c,
                })
                .ToList();
            return Results.Ok(new { Meaning = snapshot.Has(id), Kind = wanted, Mode = mode is "meaning" or "model" ? mode : "mixed", Model = mode == "model" ? snapshot.For(model)?.Model : null, Films = films });
        });

        admin.MapPut("/movies/{id:guid}", async (Guid id, MovieEdit edit, Database database, LibrarySync sync, JellyfinClient jellyfin, MovieHistory history, CancellationToken ct) =>
        {
            await using var db = database.Open();
            var movie = await db.Movies.FirstOrDefaultAsync(m => m.ItemId == id, ct);
            if (movie is null) return Results.NotFound();
            var tagsBefore = MovieHistory.Tags(movie);
            var issueBefore = movie.Issue;

            static string Json(IEnumerable<string> values) => JsonSerializer.Serialize(values.ToList());
            List<string> Canon(IEnumerable<string>? raw, Func<string?, string?> canonical) =>
                (raw ?? Enumerable.Empty<string>()).Select(canonical).Where(v => v is not null).Select(v => v!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var subcategories = Canon(edit.Subcategories, ClassificationVocabulary.CanonicalSubcategory);
            movie.Subcategories = Json(subcategories);
            movie.Moods = Json(Canon(edit.Moods, ClassificationVocabulary.CanonicalMood));
            movie.Themes = Json((edit.Themes ?? new()).Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct());
            movie.NarrativeStyle = ClassificationVocabulary.CanonicalNarrativeStyle(edit.NarrativeStyle);
            movie.Accessibility = ClassificationVocabulary.CanonicalAccessibility(edit.Accessibility);
            movie.Intensity = ClassificationVocabulary.CanonicalIntensity(edit.Intensity);
            movie.CriticalAcclaimScore = Math.Clamp(edit.CriticalAcclaimScore, 0, 10);
            if (movie.IsSeries)
            {
                movie.SeriesKinds = Json(Canon(edit.SeriesKinds, ClassificationVocabulary.CanonicalSeriesKind));
                movie.Format = ClassificationVocabulary.CanonicalFormat(edit.Format);
            }
            movie.IsClassified = subcategories.Count > 0;
            movie.VocabularyVersion = ClassificationVocabulary.Version;
            movie.ManuallyEdited = true;
            // Checked by a person now: nothing left to flag
            movie.Issue = null;
            movie.Checked = true;
            movie.Verified = true;
            movie.LastUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            await history.AddAsync(MovieHistory.Entry(movie, "you", null, tagsBefore,
                "Edited by you" + (issueBefore is null ? "" : "; this cleared: " + issueBefore.Replace("\n", "; "))), ct);
            return Results.Ok(Detail(movie, await LibraryNamesAsync(sync, jellyfin, ct)));
        });

        admin.MapPost("/movies/{id:guid}/retag", async (Guid id, Database database, MovieClassifier classifier, LibrarySync sync, JellyfinClient jellyfin, CancellationToken ct) =>
        {
            if (!ServerSettings.Current.HasAiKey) return Results.Problem("No AI key set (Settings → AI).", statusCode: 400);
            // Hand it back to the AI: from now on it may tag this movie again
            await using (var db = database.Open())
                await db.Movies.Where(m => m.ItemId == id).ExecuteUpdateAsync(u => u.SetProperty(m => m.ManuallyEdited, false), ct);
            MovieMetadata? movie;
            await using (var db = database.Open())
                movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.ItemId == id, ct);
            if (movie is null) return Results.NotFound();
            try
            {
                var ok = await classifier.TagNowAsync(new List<MovieMetadata> { movie }, ct);
                if (!ok) return Results.Problem("The AI answered, but without usable tags. Try again.", statusCode: 502);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return Results.Problem("The AI call failed: " + error.Message, statusCode: 502);
            }
            await using (var db = database.Open())
                movie = await db.Movies.AsNoTracking().FirstAsync(m => m.ItemId == id, ct);
            return Results.Ok(Detail(movie, await LibraryNamesAsync(sync, jellyfin, ct)));
        });

        // ---------- issues ----------

        admin.MapGet("/issues", async (MovieStore store, LibrarySync sync, JellyfinClient jellyfin, WebLookup web, CancellationToken ct) =>
        {
            var names = await LibraryNamesAsync(sync, jellyfin, ct);
            // Films and series: series go through the same steps, so their tags need checking too
            var movies = (await store.GetAllTitlesAsync(ct)).Where(m => !ServerSettings.Current.IsLibraryExcluded(m.Libraries)).ToList();
            var usage = web.ThisMonth;
            var s = ServerSettings.Current;
            return Results.Ok(new
            {
                Items = movies.Where(m => m.Issue is not null).OrderBy(m => m.Title, StringComparer.OrdinalIgnoreCase).Select(m => new
                {
                    Summary = Summary(m, names),
                    Lines = m.Issue!.Split('\n'),
                    Choices = Objection.Choices(m),
                    LookupHelps = Objection.LookupHelps(m),
                    LookedUp = m.WebNotes is not null,
                    FoundOnWeb = !string.IsNullOrEmpty(m.WebNotes),
                    Lookup = _lookupAllRunning == 1 ? LookupState(m.ItemId) : null,
                }),
                Tagged = movies.Count(m => m.IsClassified),
                Trust = movies.GroupBy(m => m.Trust).ToDictionary(g => g.Key, g => g.Count()),
                NotLookedUp = movies.Count(WebSweep.Wanted),
                RescanEligible = movies.Count(Rescan.Eligible),
                Checked = movies.Count(m => m.IsClassified && m.Checked),
                s.CheckEnabled,
                s.CheckModel,
                Web = new
                {
                    Configured = WebLookup.Configured, s.WebLookupAuto, Budget = s.WebLookupBudget, usage.Lookups, usage.Dollars, usage.Today, PerDay = s.WebLookupsPerDay, Blocked = web.Blocked(),
                    Free = WebLookup.Free,
                    Exa = new { On = s.ExaOn, web.ExaMonth.Lookups, web.ExaMonth.Dollars, Budget = s.WebLookupBudget },
                    Parallel = new { On = s.ParallelOn, web.ParallelMonth.Lookups, web.ParallelMonth.Dollars, Budget = s.ParallelBudget, Free = WebLookup.ParallelFree, Mode = WebLookup.ParallelModeInUse },
                    Engines = SearchEngines.For(s).Select(e => new
                    {
                        e.Id, Name = SearchEngines.Get(e.Id).Name, e.On, Used = web.Used(e), e.Allowance, e.Period,
                        web.EngineMonth(e.Id).Dollars, e.Budget, Free = SearchEngines.Free(s, e.Id), Unavailable = web.Unavailable(e),
                        Mode = e.Id == "parallel" ? WebLookup.ParallelModeInUse : null,
                    }),
                },
                LookingUpAll = _lookupAllRunning == 1,
                LookupDone = _lookupDone,
                LookupTotal = _lookupTotal,
            });
        });

        admin.MapPost("/movies/{id:guid}/fine", async (Guid id, Database database, MovieHistory history, CancellationToken ct) =>
        {
            await using var db = database.Open();
            if (await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.ItemId == id, ct) is { } movie)
                await history.AddAsync(MovieHistory.Entry(movie, "you", null, null,
                    "Marked as checked by you" + (movie.Issue is null ? "" : "; this cleared: " + movie.Issue.Replace("\n", "; "))), ct);
            await db.Movies.Where(m => m.ItemId == id).ExecuteUpdateAsync(u => u
                .SetProperty(m => m.Issue, (string?)null)
                .SetProperty(m => m.Checked, true)
                .SetProperty(m => m.Verified, true), ct);
            return Results.Ok();
        });

        // Two AIs disagree: take the second one's side
        admin.MapPost("/movies/{id:guid}/follow", async (Guid id, FollowChoice body, Database database, MovieHistory history, CancellationToken ct) =>
        {
            await using var db = database.Open();
            var movie = await db.Movies.FirstOrDefaultAsync(m => m.ItemId == id, ct);
            if (movie is null) return Results.NotFound();
            var issue = movie.Issue;
            var choice = Objection.Choices(movie).FirstOrDefault(c => c.Id == body.Choice);
            if (choice is null || issue != string.Join("\n", body.Lines ?? new()))
                return Results.Problem("This title's tags or issues changed in the meantime. Reload and look again.", statusCode: 409);
            var before = MovieHistory.Tags(movie);
            Objection.Apply(movie, choice);
            await db.SaveChangesAsync(ct);
            await history.AddAsync(MovieHistory.Entry(movie, "you", null, before,
                (choice.Id == Objection.Swap ? "You followed the second opinion" : "You removed what the second opinion called wrong")
                + "; this cleared: " + issue!.Replace("\n", "; ")), ct);
            return Results.Ok();
        });

        // What happened to a film's tags, oldest first
        admin.MapGet("/movies/{id:guid}/history", async (Guid id, MovieHistory history, CancellationToken ct) =>
            Results.Ok((await history.ForAsync(id, ct)).Select(h => new
            {
                At = DateTime.SpecifyKind(h.At, DateTimeKind.Utc), h.Step, h.Model, h.Text,
                Before = h.Before is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(h.Before),
                After = h.After is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(h.After),
            })));

        admin.MapPost("/movies/{id:guid}/lookup", async (Guid id, Database database, MovieClassifier classifier, WebLookup web, LibrarySync sync, JellyfinClient jellyfin, CancellationToken ct) =>
        {
            if (!ServerSettings.Current.HasAiKey) return Results.Problem("No AI key set (AI page).", statusCode: 400);
            if (web.Blocked() is { } why) return Results.Problem(why, statusCode: 400);
            MovieMetadata? movie;
            await using (var db = database.Open())
                movie = await db.Movies.AsNoTracking().FirstOrDefaultAsync(m => m.ItemId == id, ct);
            if (movie is null) return Results.NotFound();
            try { movie = await classifier.LookUpAndTagAsync(movie, ct); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                return Results.Problem("Lookup failed: " + error.Message, statusCode: 502);
            }
            return Results.Ok(Detail(movie, await LibraryNamesAsync(sync, jellyfin, ct)));
        });

        // Every open issue a lookup can help with: look up on the web and tag again, in the background
        admin.MapPost("/issues/lookup-all", (MovieStore store, MovieClassifier classifier, AIProviderFactory ai, WebLookup web, IHostApplicationLifetime life, ILoggerFactory logs) =>
        {
            if (!ServerSettings.Current.HasAiKey) return Results.Problem("No AI key set (AI page).", statusCode: 400);
            if (web.Blocked() is { } why) return Results.Problem(why, statusCode: 400);
            if (Interlocked.Exchange(ref _lookupAllRunning, 1) == 1) return Results.Accepted();
            var log = logs.CreateLogger("Pickyfin.Server.Issues");
            _ = Task.Run(async () =>
            {
                var ct = life.ApplicationStopping;
                try
                {
                    var open = (await store.GetAllTitlesAsync(ct))
                        .Where(m => m.Issue is not null && Objection.LookupHelps(m) && !ServerSettings.Current.IsLibraryExcluded(m.Libraries))
                        .OrderBy(m => m.IsSeries).ToList(); // films first
                    log.LogInformation("Look up all: {What} flagged, {Batch} per AI call", Titles.Count(open), MovieClassifier.BatchSize);
                    lock (LookupGate) { _lookupWaiting = open.Select(m => m.ItemId).ToHashSet(); _lookupWorking = new(); _lookupDone = 0; _lookupTotal = open.Count; }
                    // Look up 20, then describe those 20 in one AI call: no flood of requests to the provider
                    var done = 0;
                    var provider = ai.GetProvider();
                    var size = MovieClassifier.BatchSize;
                    TaggingEta.Start(open.Count, size);
                    try
                    {
                        for (var i = 0; i < open.Count; i += size)
                        {
                            if (web.Blocked() is { } stop) { log.LogInformation("Stopped: {Why}", stop); break; }
                            var batch = open.Skip(i).Take(size).ToList();
                            TaggingEta.BatchStarted(open.Count - i);
                            lock (LookupGate) { _lookupWorking = batch.Select(m => m.ItemId).ToHashSet(); _lookupWaiting.ExceptWith(_lookupWorking); }
                            Activity.Background = $"Look up all: titles {i + 1}–{i + batch.Count} of {open.Count}";
                            Jobs.Running("lookupall", "Look up all flagged titles", $"Titles {i + 1}–{i + batch.Count} of {open.Count} ({Titles.Count(batch)})");
                            log.LogInformation("Look up all: titles {Start}–{End} of {Total}", i + 1, i + batch.Count, open.Count);
                            var before = done;
                            try { done += await classifier.LookUpAndTagManyAsync(provider, batch, ct); }
                            catch (Exception error) when (error is not OperationCanceledException)
                            {
                                log.LogWarning("Look up all: titles {Start}–{End} failed: {Error}", i + 1, i + batch.Count, error.Message);
                            }
                            lock (LookupGate) { _lookupWorking = new(); _lookupDone = i + batch.Count; }
                            if (done - before < batch.Count && web.Blocked() is null)
                                log.LogWarning("Look up all: only {Looked} of {Count} looked up in this group", done - before, batch.Count);
                            TaggingEta.BatchDone();
                        }
                    }
                    finally
                    {
                        TaggingEta.Stop();
                        Activity.Background = null;
                        lock (LookupGate) { _lookupWaiting = new(); _lookupWorking = new(); }
                    }
                    var left = (await store.GetAllTitlesAsync(ct)).Count(m => m.Issue is not null);
                    log.LogInformation("Look up all finished: {Done} looked up and described again; {Left} issue(s) left", done, left);
                    Jobs.Idle("lookupall", "Look up all flagged titles", "Done");
                }
                catch (OperationCanceledException) { }
                finally { Interlocked.Exchange(ref _lookupAllRunning, 0); }
            });
            return Results.Accepted();
        });

        admin.MapGet("/movies/{id:guid}/poster", async (Guid id, JellyfinClient jellyfin, HttpContext http, CancellationToken ct) =>
        {
            HttpResponseMessage response;
            try { response = await jellyfin.GetPosterAsync(id, ct); }
            catch (Exception error) when (error is JellyfinException or HttpRequestException) { return Results.NotFound(); }
            using var _ = response;
            if (!response.IsSuccessStatusCode) return Results.NotFound();
            http.Response.Headers.CacheControl = "private, max-age=86400";
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            return Results.File(bytes, response.Content.Headers.ContentType?.MediaType ?? "image/jpeg");
        });

        // ---------- one person's data ----------

        admin.MapGet("/users/{id:guid}/details", async (Guid id, Database database, JellyfinClient jellyfin, MovieStore store, Curation.Curator curator, CancellationToken ct) =>
        {
            UserProfile? user;
            List<LetterboxdFilm> films;
            List<ManagedPlaylist> playlists;
            List<RowPin> pins;
            await using (var db = database.Open())
            {
                pins = await db.Pins.AsNoTracking().Where(p => p.UserId == id).ToListAsync(ct);
                user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == id, ct);
                films = await db.Letterboxd.AsNoTracking().Where(f => f.UserId == id).ToListAsync(ct);
                playlists = await db.Playlists.AsNoTracking().Where(p => p.UserId == id).OrderBy(p => p.Slot).ToListAsync(ct);
            }
            if (user is null) return Results.NotFound();
            var library = (await store.GetAllTitlesAsync(ct)).ToDictionary(m => m.ItemId);
            string Name(Guid? itemId) => itemId is { } i && library.TryGetValue(i, out var m) ? $"{m.Title} ({(m.IsSeries ? Ai.ClassificationPrompt.Aired(m) : m.ReleaseYear)})" : "";

            List<JellyfinItem> items;
            try { items = await jellyfin.GetMoviesAsync(id, withDetails: false, ct); }
            catch (Exception error) when (error is JellyfinException or HttpRequestException) { items = new(); }
            var ignored = user.IgnoredIds();
            var played = items
                .Where(i => i.UserData is { Played: true })
                .OrderByDescending(i => i.UserData!.LastPlayedDate ?? DateTime.MinValue)
                .Take(300)
                .Select(i => new
                {
                    i.Id,
                    Title = i.Name,
                    Year = i.ProductionYear,
                    LastPlayed = i.UserData!.LastPlayedDate,
                    Ignored = ignored.Contains(i.Id),
                    Counted = !ignored.Contains(i.Id) && (user.CountHistoryFrom is null || (i.UserData.LastPlayedDate ?? DateTime.MinValue) >= user.CountHistoryFrom),
                })
                .ToList();

            object Film(LetterboxdFilm f) => new { f.Title, f.Year, f.Rating, f.Date, f.Source, InLibrary = Name(f.ItemId), f.ItemId };
            // Series they watched and whether each counts toward their taste in films
            var weight = ServerSettings.Current.SeriesWeight;
            var watchedSeries = await curator.SeriesWatchedAsync(user, ct, all: true);
            // The ones that join their taste now (described, among the most recent that count), with their weight
            var inTaste = Curation.SeriesTaste.ForTaste(watchedSeries.Where(w => w.Counts), weight).ToDictionary(x => x.Title.ItemId, x => x.Weight);
            var series = watchedSeries.Select(w => new
            {
                Id = w.Series.ItemId,
                w.Series.Title,
                Aired = Ai.ClassificationPrompt.Aired(w.Series),
                w.Episodes,
                Of = w.Series.Episodes,
                w.Seasons,
                w.LastWatched,
                w.Level,
                Tagged = w.Series.IsClassified,
                Weight = inTaste.TryGetValue(w.Series.ItemId, out var counts) ? (int)Math.Round(counts * 100) : 0,
            }).ToList();
            return Results.Ok(new
            {
                user.UserId,
                user.Name,
                History = played,
                Series = series,
                SeriesWeight = weight,
                Letterboxd = new
                {
                    Use = user.UseLetterboxd,
                    Username = user.LetterboxdUsername,
                    Synced = user.LetterboxdSynced,
                    Status = user.LetterboxdStatus,
                    Watched = LetterboxdSync.SameFilms(films.Where(f => f.Kind == "watched"))
                        .Select(g => g.OrderByDescending(f => f.Rating is not null).ThenByDescending(f => f.Date).First())
                        .OrderByDescending(f => f.Date ?? DateTime.MinValue).Select(Film),
                    // Once watched, a film is no longer "to watch"
                    Watchlist = films.Where(f => f.Kind == "watchlist")
                        .Where(w => !films.Any(f => f.Kind == "watched" && (w.ItemId is not null ? f.ItemId == w.ItemId : LetterboxdSync.Normalize(f.Title) == LetterboxdSync.Normalize(w.Title) && f.Year == w.Year)))
                        .DistinctBy(f => $"{LetterboxdSync.Normalize(f.Title)}|{f.Year}")
                        .OrderByDescending(f => f.ItemId is not null).ThenBy(f => f.Title).Select(Film),
                },
                BriefTags = BriefProfile.FromJson(user.BriefProfile)?.Effective(),
                Rows = playlists.OrderBy(p => Array.IndexOf(Curator.Slots, p.Slot) is var i && i < 0 ? 99 : i).Select(p =>
                {
                    var added = Ids.Parse(pins.FirstOrDefault(x => x.Slot == p.Slot)?.Items).ToHashSet();
                    return new
                    {
                        p.Slot,
                        p.Name,
                        Kind = Curator.IsSeriesSlot(p.Slot) ? MovieMetadata.SeriesKind : MovieMetadata.MovieKind,
                        Movies = Ids.Parse(p.Items).Select(g => new { Id = g, Title = Name(g), Added = added.Contains(g) }),
                    };
                }),
                Hidden = user.HiddenIds().Select(g => new { Id = g, Title = Name(g) }).Where(m => m.Title != ""),
            });
        });

        // ---------- editing someone's rows ----------

        admin.MapPut("/users/{id:guid}/rows/{slot}", async (Guid id, string slot, RowEdit edit, Database database, MovieStore store, PlaylistWriter writer, CancellationToken ct) =>
        {
            if (!Curator.Slots.Contains(slot)) return Results.NotFound();
            // A film row holds films, a series row series
            var library = (await store.GetAllTitlesAsync(ct)).Where(m => m.IsSeries == Curator.IsSeriesSlot(slot)).ToDictionary(m => m.ItemId);
            var items = edit.Items.Where(library.ContainsKey).Distinct().ToList();
            var added = (edit.Added ?? new()).Where(items.Contains).ToList();
            string name;
            await using (var db = database.Open())
            {
                var user = await db.Users.FindAsync(new object[] { id }, ct);
                if (user is null) return Results.NotFound();
                var playlist = await db.Playlists.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == id && p.Slot == slot, ct);
                name = playlist?.Name ?? (slot == "recommended" ? Curator.RecommendedName : slot == "series-recommended" ? Curator.SeriesRecommendedName : "");
                if (name == "") return Results.Problem("This row doesn't exist right now.", statusCode: 409);

                // Taken out = never recommended to this person again; added = stays in this row
                if (edit.Removed is { Count: > 0 } removed)
                {
                    var hidden = user.HiddenIds();
                    hidden.UnionWith(removed);
                    user.HiddenItems = Ids.Join(hidden);
                }
                var pin = await db.Pins.FirstOrDefaultAsync(p => p.UserId == id && p.Slot == slot, ct);
                if (added.Count == 0) { if (pin is not null) db.Pins.Remove(pin); }
                else if (pin is null) db.Pins.Add(new RowPin { UserId = id, Slot = slot, Items = Ids.Join(added) });
                else pin.Items = Ids.Join(added);
                await db.SaveChangesAsync(ct);
            }
            await writer.WriteRowAsync(id, new PickRow(slot, name, items), ct);
            return Results.Ok();
        });

        // Lets the AI recommend a movie to this person again
        admin.MapDelete("/users/{id:guid}/hidden/{item:guid}", async (Guid id, Guid item, Database database, CancellationToken ct) =>
        {
            await using var db = database.Open();
            var user = await db.Users.FindAsync(new object[] { id }, ct);
            if (user is null) return Results.NotFound();
            var hidden = user.HiddenIds();
            hidden.Remove(item);
            user.HiddenItems = Ids.Join(hidden);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        admin.MapPut("/users/{id:guid}/letterboxd", async (Guid id, LetterboxdSettings body, Database database, LetterboxdSync letterboxd, RefreshService worker, CancellationToken ct) =>
        {
            UserProfile? user;
            await using (var db = database.Open())
            {
                user = await db.Users.FindAsync(new object[] { id }, ct);
                if (user is null) return Results.NotFound();
                user.UseLetterboxd = body.Use;
                user.LetterboxdUsername = LetterboxdSync.CleanUsername(body.Username);
                // Links from the old plugin are no longer used
                user.LetterboxdWatchlistUrl = null;
                user.LetterboxdRatingsUrl = null;
                user.RefreshRequested = true;
                await db.SaveChangesAsync(ct);
            }
            // Fetch right away so the page can show what was found
            if (user.UseLetterboxd && LetterboxdSync.HasOnlineSource(user)) await letterboxd.SyncAsync(user, ct);
            worker.Wake();
            return Results.Ok();
        });

        // A film watched somewhere else: marked as watched in Jellyfin, so it counts like any other
        admin.MapPost("/users/{id:guid}/watched", async (Guid id, WatchedEntry entry, Database database, JellyfinClient jellyfin, RefreshService worker, CancellationToken ct) =>
        {
            if (entry.Date is { } d && d.Date > DateTime.UtcNow.Date.AddDays(1)) return Results.Problem("That day hasn't come yet.", statusCode: 400);
            try { await jellyfin.MarkPlayedAsync(id, entry.ItemId, entry.Date is { } day ? DateTime.SpecifyKind(day.Date.AddHours(12), DateTimeKind.Utc) : DateTime.UtcNow, ct); }
            catch (JellyfinException error) { return Results.Problem(error.Message, statusCode: 502); }
            await using var db = database.Open();
            await db.Users.Where(u => u.UserId == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RefreshRequested, true), ct);
            worker.Wake();
            return Results.Ok();
        });

        // A watched film that shouldn't shape taste (or should again); it stays watched
        admin.MapPut("/users/{id:guid}/watched/{item:guid}/counts", async (Guid id, Guid item, WatchCounts body, Database database, RefreshService worker, CancellationToken ct) =>
        {
            await using var db = database.Open();
            var user = await db.Users.FirstOrDefaultAsync(u => u.UserId == id, ct);
            if (user is null) return Results.NotFound();
            var ignored = user.IgnoredIds();
            if (body.Counts) ignored.Remove(item); else ignored.Add(item);
            user.IgnoredWatches = Ids.Join(ignored);
            user.RefreshRequested = true;
            await db.SaveChangesAsync(ct);
            worker.Wake();
            return Results.Ok();
        });

        admin.MapDelete("/users/{id:guid}/watched/{item:guid}", async (Guid id, Guid item, Database database, JellyfinClient jellyfin, RefreshService worker, CancellationToken ct) =>
        {
            try { await jellyfin.MarkUnplayedAsync(id, item, ct); }
            catch (JellyfinException error) { return Results.Problem(error.Message, statusCode: 502); }
            await using var db = database.Open();
            await db.Users.Where(u => u.UserId == id).ExecuteUpdateAsync(u => u.SetProperty(x => x.RefreshRequested, true), ct);
            worker.Wake();
            return Results.Ok();
        });

        admin.MapPost("/users/{id:guid}/letterboxd/import", async (Guid id, IFormFile file, Database database, LetterboxdSync letterboxd, RefreshService worker, CancellationToken ct) =>
        {
            UserProfile? user;
            await using (var db = database.Open())
                user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == id, ct);
            if (user is null) return Results.NotFound();
            try
            {
                await using var stream = file.OpenReadStream();
                var status = await letterboxd.ImportExportAsync(user, stream, file.FileName, ct);
                worker.Wake();
                return Results.Ok(new { Status = status });
            }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException)
            {
                return Results.Problem(error.Message, statusCode: 400);
            }
        }).DisableAntiforgery();

        admin.MapDelete("/users/{id:guid}/letterboxd", async (Guid id, Database database, RefreshService worker, CancellationToken ct) =>
        {
            await using var db = database.Open();
            await db.Letterboxd.Where(f => f.UserId == id).ExecuteDeleteAsync(ct);
            await db.Users.Where(u => u.UserId == id).ExecuteUpdateAsync(u => u
                .SetProperty(x => x.LetterboxdStatus, (string?)null)
                .SetProperty(x => x.LetterboxdSynced, (DateTime?)null)
                .SetProperty(x => x.RefreshRequested, true), ct);
            worker.Wake();
            return Results.Ok();
        });
    }
}
