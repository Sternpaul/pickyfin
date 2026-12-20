using System.Text;
using System.Text.Json;
using Pickyfin.Server.Ai;
using Pickyfin.Server.Data;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Jellyfin;
using Pickyfin.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Pickyfin.Server.Curation;

/// <summary>One row of picks: becomes one playlist, which the TV app shows as one row.</summary>
public sealed record PickRow(string Slot, string Name, List<Guid> Items);

public sealed record CurationResult(List<PickRow> Rows, string Summary);

/// <summary>
/// Picks recommendations for one user:
/// 1. history: movies finished on or after the user's "count from" date
/// 2. shortlist (no AI): unwatched movies scored against the brief, the counted
///    history and acclaim, with a cap per subcategory so it isn't one-note
/// 3. choice (one AI call): the AI picks the "Recommended for you" row from the
///    shortlist, reading the brief and the history
/// 4. "Because You Watched …" rows for the two most recent counted watches, ranked
///    by similarity to that movie, nudged by the brief
/// Series someone watched join the counted history as taste (see SeriesTaste).
/// Series get the same steps in rows of their own ("Series for you", "Because You Watched" a
/// series), from series they haven't started; films they watched count as taste there too.
/// </summary>
public sealed class Curator
{
    public const string RecommendedName = "Recommended for you";
    public const string BecausePrefix = "Because You Watched ";
    /// <summary>The TV app shows this playlist as its own row after the recommendations.</summary>
    public const string WatchlistName = "Letterboxd Watchlist";
    public const string SeriesRecommendedName = "Series for you";
    public static readonly string[] Slots = { "recommended", "because-1", "because-2", "series-recommended", "series-because-1", "series-because-2" };
    /// <summary>Series rows: kept by this server, not written to Jellyfin as playlists.</summary>
    public static bool IsSeriesSlot(string slot) => slot.StartsWith("series-", StringComparison.Ordinal);

    private readonly JellyfinClient _jellyfin;
    private readonly MovieStore _store;
    private readonly AIProviderFactory _ai;
    private readonly ILogger<Curator> _logger;
    private readonly Database _database;
    private readonly SimilarityEngine _similarity = new() { KeywordWeight = SimilarityEngine.StandardKeywordWeight };

    private readonly Meaning _meaning;

    public Curator(JellyfinClient jellyfin, MovieStore store, AIProviderFactory ai, Database database, Meaning meaning, ILogger<Curator> logger)
    {
        _meaning = meaning;
        _database = database;
        _jellyfin = jellyfin;
        _store = store;
        _ai = ai;
        _logger = logger;
    }

    private static ServerSettings Settings => ServerSettings.Current;

    public async Task<CurationResult> CurateAsync(UserProfile user, BriefProfile? brief, CancellationToken cancellationToken)
    {
        var library = (await _store.GetAllMoviesAsync(cancellationToken)).ToDictionary(m => m.ItemId);
        // The admin's edits: movies they added to a row, and movies they took out
        Dictionary<string, List<Guid>> pinned;
        await using (var db = _database.Open())
            pinned = (await db.Pins.AsNoTracking().Where(p => p.UserId == user.UserId).ToListAsync(cancellationToken))
                .ToDictionary(p => p.Slot, p => Ids.Parse(p.Items).Where(library.ContainsKey).ToList());
        var hidden = user.HiddenIds().Where(library.ContainsKey).Select(i => Identity(library[i])).ToHashSet();
        var visible = await _jellyfin.GetMoviesAsync(user.UserId, withDetails: false, cancellationToken);

        // 1. Counted history, newest first
        var history = visible
            .Where(i => i.UserData is { Played: true })
            .Where(i => user.CountHistoryFrom is null || (i.UserData!.LastPlayedDate ?? DateTime.MinValue) >= user.CountHistoryFrom)
            .OrderByDescending(i => i.UserData!.LastPlayedDate ?? DateTime.MinValue)
            .Select(i => library.GetValueOrDefault(i.Id))
            .Where(m => m is not null)
            .Select(m => m!)
            .ToList();
        // What shapes taste: the counted history without the films set not to count
        var ignored = user.IgnoredIds();
        var counted = history.Where(m => !ignored.Contains(m.ItemId)).ToList();

        // Candidates: what this user may see and hasn't finished or started
        var candidates = visible
            .Where(i => i.UserData is not { Played: true } && (i.UserData?.PlaybackPositionTicks ?? 0) == 0)
            .Select(i => library.GetValueOrDefault(i.Id))
            .Where(m => m is not null && !Settings.IsLibraryExcluded(m.Libraries))
            .Select(m => m!)
            .ToList();
        if (brief is not null)
            candidates = candidates.Where(m => !IsAvoided(m, brief)).ToList();

        // Letterboxd: their own account, so it counts in full (unlike a shared TV's history)
        var lb = await LoadLetterboxdAsync(user, library, cancellationToken);

        // The same film can sit in several libraries (e.g. "Movies" and "Greek Movies");
        // recommend it once, and not at all if any copy was watched, here or on Letterboxd
        var seen = history.Concat(lb.Watched).Select(Identity).ToHashSet();
        candidates = candidates
            .Where(m => !seen.Contains(Identity(m)) && !hidden.Contains(Identity(m)))
            .GroupBy(Identity)
            .Select(g => g.OrderByDescending(m => m.IsClassified).First())
            .ToList();

        // Tuning: skip weakly rated films (only where a rating is known)
        if (Settings.MinRating > 0)
            candidates = candidates.Where(m => m.RealRating is not { } rating || rating >= Settings.MinRating).ToList();

        // Series in order: a later part waits until the earlier parts this person can watch are seen
        var reachable = visible.Select(i => library.GetValueOrDefault(i.Id)).Where(m => m?.CollectionId is not null).Select(m => m!).ToList();
        if (reachable.Count > 0)
        {
            var earlierUnseen = reachable.Where(m => !seen.Contains(Identity(m)))
                .GroupBy(m => m.CollectionId!.Value)
                .ToDictionary(g => g.Key, g => g.Select(m => (Year: m.ReleaseYear ?? 0, Id: Identity(m))).ToList());
            candidates = candidates.Where(c => c.CollectionId is not { } col || !earlierUnseen.TryGetValue(col, out var parts)
                || !parts.Any(p => p.Id != Identity(c) && p.Year > 0 && p.Year < (c.ReleaseYear ?? 0))).ToList();
        }

        // Added movies stay until watched, and the AI doesn't pick them a second time
        foreach (var key in pinned.Keys.ToList())
            pinned[key] = pinned[key].Where(i => !seen.Contains(Identity(library[i]))).ToList();
        var pinnedIds = pinned.Values.SelectMany(v => v).Select(i => Identity(library[i])).ToHashSet();
        var pinnedCount = pinned.Values.Sum(v => v.Count);
        candidates = candidates.Where(m => !pinnedIds.Contains(Identity(m))).ToList();
        List<Guid> Pins(string key) => pinned.GetValueOrDefault(key) ?? new();

        // Nothing left among the films: their rows stay empty, series still get theirs
        var noFilmsLeft = candidates.Count == 0 && pinnedCount == 0;

        // What they were shown last time, so rows change between refreshes
        var shownBefore = await LastPicksAsync(user.UserId, cancellationToken);

        // Tags and meaning together: how alike two films are, and how well one fits the description
        var meaning = await _meaning.SnapshotAsync(cancellationToken);
        var meaningWeight = meaning.Any ? Math.Clamp(Settings.MeaningWeight, 0, 100) / 100.0 : 0;
        double Similar(MovieMetadata a, MovieMetadata b) =>
            Meaning.Blend(_similarity.CalculateSimilarity(a, b), meaningWeight > 0 ? meaning.Score(a.ItemId, b.ItemId) : null, meaningWeight);
        // "Less action" lowers the fit, so it weighs as much as the description does against their history
        double BriefFit(MovieMetadata m) =>
            brief is null ? 0 : Meaning.Blend(BriefScore(m, brief), meaningWeight > 0 ? meaning.BriefScore(user.UserId, m.ItemId) : null, meaningWeight) - LessPenalty(m, brief);

        // 2. Shortlist
        var recentHistory = counted.Take(30).ToList();
        // Series they watched (all of them, with whether each counts): taste in films (weighed by
        // Tuning), and what series rows build on
        var seriesData = await LoadSeriesAsync(user, cancellationToken);
        var seriesAll = seriesData is { } sd ? SeriesTaste.Read(sd.Episodes, sd.Series, user.CountHistoryFrom, all: true) : new();
        var seriesCounting = seriesAll.Where(w => w.Counts).ToList();
        var seriesWatched = Settings.SeriesWeight > 0 ? seriesCounting : new();
        // Taste: recent watches here plus films they rated well on Letterboxd, plus their series
        var filmTaste = recentHistory.Concat(lb.Liked.Take(20)).DistinctBy(Identity).ToList();
        var taste = filmTaste.Select(m => (Title: m, Weight: 1.0))
            .Concat(SeriesTaste.ForTaste(seriesWatched, Settings.SeriesWeight))
            .ToList();
        var scored = candidates
            .Select(m => (Movie: m, Score: Score(m, brief, taste, Similar, BriefFit) + LetterboxdNudge(m, lb, Similar) + TuningNudge(m, shownBefore)))
            .OrderByDescending(x => x.Score)
            .ToList();
        var shortlist = Diversify(scored.Select(x => x.Movie), Settings.ShortlistSize);

        // 3. AI picks the main row
        var perRow = Math.Clamp(Settings.PicksPerRow, 5, 50);
        var wanted = Math.Max(0, perRow - Pins("recommended").Count);
        List<Guid> recommended;
        string how;
        if (wanted == 0 || shortlist.Count == 0)
        {
            recommended = new();
            how = noFilmsLeft ? "no films left to recommend" : "main row filled by you";
        }
        else try
        {
            recommended = await AskAiAsync(user, brief, recentHistory, seriesWatched, lb, shortlist, wanted, forSeries: false, cancellationToken);
            how = "AI picked from a shortlist of " + shortlist.Count;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("AI pick failed for {User}, using the shortlist order instead: {Error}", user.Name, error.Message);
            recommended = new();
            how = "shortlist order (AI unavailable: " + error.Message + ")";
        }
        // Top up from the shortlist if the AI returned fewer
        foreach (var movie in shortlist)
        {
            if (recommended.Count >= wanted) break;
            if (!recommended.Contains(movie.ItemId)) recommended.Add(movie.ItemId);
        }
        recommended = Pins("recommended").Concat(recommended.Take(wanted)).ToList();

        var rows = new List<PickRow>();
        if (recommended.Count > 0) rows.Add(new("recommended", RecommendedName, recommended));

        // 4. Because You Watched: two most recent counted watches with tags
        var used = new HashSet<Guid>(recommended);
        var countryShares = BecauseRow.CountryShares(library.Values);
        var slot = 1;
        foreach (var seed in counted.Where(m => m.IsClassified).DistinctBy(Identity).Take(Math.Clamp(Settings.BecauseRows, 0, 2)))
        {
            var mine = Pins($"because-{slot}");
            var seedScores = candidates
                .Where(m => !used.Contains(m.ItemId))
                .Select(m => (Movie: m, Score: Similar(seed, m) * 0.75 + BriefFit(m) * 0.25));
            var picked = BecauseRow.Pick(seed, seedScores, countryShares, Math.Max(0, perRow - mine.Count), BecauseRow.Strengths.FromSettings(Settings));
            var similar = picked.Select(p => p.Movie.ItemId).ToList();
            if (similar.Count + mine.Count < 5) continue;
            var reasons = picked.Where(p => p.Reason is not null).GroupBy(p => p.Reason!)
                .Select(g => $"{g.Count()} for {g.Key} ({string.Join(", ", g.Select(p => p.Movie.Title))})").ToList();
            _logger.LogInformation("{User}, because of {Seed}: {Tags} by tags{Extra}", user.Name, seed.Title,
                picked.Count(p => p.Reason is null), reasons.Count == 0 ? "" : "; " + string.Join("; ", reasons));
            similar = mine.Concat(similar).ToList();
            used.UnionWith(similar);
            rows.Add(new($"because-{slot++}", BecausePrefix + seed.Title, similar));
        }

        var lbText = lb.Any ? $"; Letterboxd {lb.Watched.Count} watched, {lb.Watchlist.Count} on watchlist in library" : "";
        var pinText = pinnedCount > 0 ? $"; {pinnedCount} added by you" : "";
        var seriesText = seriesWatched.Count > 0 ? $", {seriesWatched.Count} series ({seriesWatched.Count(w => w.Finished)} finished)" : "";
        var filmRows = rows.Count;

        // 5. Series rows, the same steps from the series they haven't started
        var seriesSummary = "series rows off";
        if (Settings.SeriesRecommendations && seriesData is { } data)
        {
            var (seriesRows, text) = await CurateSeriesAsync(user, brief, filmTaste, seriesCounting, data, shownBefore, Similar, BriefFit, perRow, cancellationToken);
            rows.AddRange(seriesRows);
            seriesSummary = text;
        }

        var summary = $"Films: {filmRows} row(s){pinText}; {counted.Count} counted watch(es){seriesText}; brief {(brief is null || brief.IsEmpty ? "not set" : "used")}{lbText}; {how}. Series: {seriesSummary}.";
        return new CurationResult(rows, summary);
    }

    /// <summary>
    /// "Series for you" and "Because You Watched" a series: the same steps as for films. Candidates are
    /// series this person may see and hasn't started (started ones are Jellyfin's "Next Up"). Taste is
    /// the series they watched, and their films (weighed by Tuning).
    /// </summary>
    private async Task<(List<PickRow> Rows, string Summary)> CurateSeriesAsync(UserProfile user, BriefProfile? brief, List<MovieMetadata> filmTaste,
        List<SeriesWatch> watched, (List<JellyfinItem> Episodes, Dictionary<Guid, MovieMetadata> Series) data, HashSet<Guid> shownBefore,
        Func<MovieMetadata, MovieMetadata, double> similar, Func<MovieMetadata, double> briefFit, int perRow, CancellationToken cancellationToken)
    {
        var library = data.Series;
        var visible = await _jellyfin.GetSeriesAsync(user.UserId, withDetails: false, cancellationToken);
        // Started: any episode played (at any time), or Jellyfin says part of it was played
        var started = data.Episodes.Where(e => e.SeriesId is not null).Select(e => e.SeriesId!.Value)
            .Concat(visible.Where(i => i.UserData is { Played: true } || (i.UserData?.PlayedPercentage ?? 0) > 0).Select(i => i.Id))
            .Where(library.ContainsKey).Select(i => Identity(library[i])).ToHashSet();
        var hidden = user.HiddenIds().Where(library.ContainsKey).Select(i => Identity(library[i])).ToHashSet();

        Dictionary<string, List<Guid>> pinned;
        await using (var db = _database.Open())
            pinned = (await db.Pins.AsNoTracking().Where(p => p.UserId == user.UserId && p.Slot.StartsWith("series-")).ToListAsync(cancellationToken))
                .ToDictionary(p => p.Slot, p => Ids.Parse(p.Items).Where(i => library.ContainsKey(i) && !started.Contains(Identity(library[i]))).ToList());
        List<Guid> Pins(string key) => pinned.GetValueOrDefault(key) ?? new();
        var pinnedIds = pinned.Values.SelectMany(v => v).Select(i => Identity(library[i])).ToHashSet();

        var candidates = visible
            .Select(i => library.GetValueOrDefault(i.Id))
            .Where(m => m is not null && !Settings.IsLibraryExcluded(m.Libraries))
            .Select(m => m!)
            .Where(m => !started.Contains(Identity(m)) && !hidden.Contains(Identity(m)) && !pinnedIds.Contains(Identity(m)))
            .Where(m => brief is null || !IsAvoided(m, brief))
            .GroupBy(Identity)
            .Select(g => g.OrderByDescending(m => m.IsClassified).First())
            .ToList();
        if (Settings.MinRating > 0)
            candidates = candidates.Where(m => m.RealRating is not { } rating || rating >= Settings.MinRating).ToList();
        if (candidates.Count == 0 && pinnedIds.Count == 0) return (new(), "none left to recommend");

        // Taste: the series they watched (their own kind counts fully), and their films (Tuning)
        var filmWeight = Math.Min(1.0, 0.7 * Math.Clamp(Settings.FilmsForSeriesWeight, 0, 100) / 50.0);
        var taste = SeriesTaste.ForTaste(watched, 50)
            .Concat(filmWeight > 0 ? filmTaste.Select(m => (Title: m, Weight: filmWeight)) : Enumerable.Empty<(MovieMetadata, double)>())
            .ToList();
        var scored = candidates
            .Select(m => (Movie: m, Score: Score(m, brief, taste, similar, briefFit) + TuningNudge(m, shownBefore)))
            .OrderByDescending(x => x.Score)
            .ToList();
        var shortlist = Diversify(scored.Select(x => x.Movie), Math.Min(Settings.ShortlistSize, 100));

        var wanted = Math.Max(0, perRow - Pins("series-recommended").Count);
        List<Guid> recommended = new();
        string how;
        if (wanted == 0 || shortlist.Count == 0) how = "main row filled by you";
        else try
        {
            recommended = await AskAiAsync(user, brief, filmTaste.Take(25).ToList(), watched, LetterboxdTaste.None, shortlist, wanted, forSeries: true, cancellationToken);
            how = "AI picked from a shortlist of " + shortlist.Count;
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("AI pick of series failed for {User}, using the shortlist order instead: {Error}", user.Name, error.Message);
            how = "shortlist order (AI unavailable: " + error.Message + ")";
        }
        foreach (var show in shortlist)
        {
            if (recommended.Count >= wanted) break;
            if (!recommended.Contains(show.ItemId)) recommended.Add(show.ItemId);
        }
        recommended = Pins("series-recommended").Concat(recommended.Take(wanted)).ToList();

        var rows = new List<PickRow>();
        if (recommended.Count > 0) rows.Add(new("series-recommended", SeriesRecommendedName, recommended));

        // Because You Watched a series: the most recent series that count, with tags
        var used = new HashSet<Guid>(recommended);
        var countryShares = BecauseRow.CountryShares(library.Values);
        var slot = 1;
        foreach (var seed in watched.Select(w => w.Series).Where(m => m.IsClassified).DistinctBy(Identity).Take(Math.Clamp(Settings.BecauseRows, 0, 2)))
        {
            var mine = Pins($"series-because-{slot}");
            var seedScores = candidates.Where(m => !used.Contains(m.ItemId))
                .Select(m => (Movie: m, Score: similar(seed, m) * 0.75 + briefFit(m) * 0.25));
            var picked = BecauseRow.Pick(seed, seedScores, countryShares, Math.Max(0, perRow - mine.Count), BecauseRow.Strengths.FromSettings(Settings));
            var similarIds = picked.Select(p => p.Movie.ItemId).ToList();
            if (similarIds.Count + mine.Count < 5) continue;
            similarIds = mine.Concat(similarIds).ToList();
            used.UnionWith(similarIds);
            rows.Add(new($"series-because-{slot++}", BecausePrefix + seed.Title, similarIds));
        }
        var pins = pinned.Values.Sum(v => v.Count);
        return (rows, $"{rows.Count} row(s){(pins > 0 ? $", {pins} added by you" : "")}, from {candidates.Count} not started; {how}");
    }

    /// <summary>
    /// The series this person watched enough of to say something about their taste, newest first.
    /// Empty when series don't count (Tuning) or Jellyfin can't be read: picks go on without them.
    /// </summary>
    /// <param name="all">Also series that don't count (sampled, reality…), and even when series are switched off: for the admin page.</param>
    public async Task<List<SeriesWatch>> SeriesWatchedAsync(UserProfile user, CancellationToken cancellationToken, bool all = false)
    {
        if (Settings.SeriesWeight <= 0 && !Settings.SeriesRecommendations && !all) return new();
        return await LoadSeriesAsync(user, cancellationToken) is { } data ? SeriesTaste.Read(data.Episodes, data.Series, user.CountHistoryFrom, all) : new();
    }

    /// <summary>The series in the library and every episode this person finished; null when there are none or Jellyfin can't be read.</summary>
    private async Task<(List<JellyfinItem> Episodes, Dictionary<Guid, MovieMetadata> Series)?> LoadSeriesAsync(UserProfile user, CancellationToken cancellationToken)
    {
        try
        {
            var series = (await _store.GetAllSeriesAsync(cancellationToken)).ToDictionary(m => m.ItemId);
            if (series.Count == 0) return null;
            var episodes = await _jellyfin.GetWatchedEpisodesAsync(user.UserId, cancellationToken);
            return (episodes, series);
        }
        catch (Exception error) when (error is JellyfinException or HttpRequestException)
        {
            _logger.LogWarning("Couldn't read the series {User} watched: {Error}", user.Name, error.Message);
            return null;
        }
    }

    /// <summary>What someone's Letterboxd says, resolved to library movies.</summary>
    internal sealed record LetterboxdTaste(
        List<MovieMetadata> Watched, List<MovieMetadata> Liked, List<MovieMetadata> Disliked,
        List<MovieMetadata> Watchlist, HashSet<Guid> WatchlistIds, List<string> RatedTitles)
    {
        public bool Any => Watched.Count > 0 || Watchlist.Count > 0;
        public static readonly LetterboxdTaste None = new(new(), new(), new(), new(), new(), new());
    }

    private async Task<LetterboxdTaste> LoadLetterboxdAsync(UserProfile user, Dictionary<Guid, MovieMetadata> library, CancellationToken cancellationToken)
    {
        if (!user.UseLetterboxd) return LetterboxdTaste.None;
        List<LetterboxdFilm> films;
        await using (var db = _database.Open())
            films = await db.Letterboxd.AsNoTracking().Where(f => f.UserId == user.UserId).ToListAsync(cancellationToken);
        if (films.Count == 0) return LetterboxdTaste.None;

        MovieMetadata? Movie(LetterboxdFilm f) => f.ItemId is { } id ? library.GetValueOrDefault(id) : null;
        var watchedFilms = films.Where(f => f.Kind == "watched").ToList();
        var watched = watchedFilms.Select(Movie).Where(m => m is not null).Select(m => m!).DistinctBy(m => m.ItemId).ToList();
        var liked = watchedFilms.Where(f => f.Rating >= 3.5).OrderByDescending(f => f.Rating).ThenByDescending(f => f.Date)
            .Select(Movie).Where(m => m is not null).Select(m => m!).DistinctBy(m => m.ItemId).ToList();
        var disliked = watchedFilms.Where(f => f.Rating is <= 2).Select(Movie).Where(m => m is not null).Select(m => m!).DistinctBy(m => m.ItemId).ToList();
        var watchlist = films.Where(f => f.Kind == "watchlist").Select(Movie).Where(m => m is not null).Select(m => m!).DistinctBy(m => m.ItemId).ToList();
        // For the AI: ratings of any film, in the library or not; extremes first
        var rated = watchedFilms.Where(f => f.Rating is not null)
            .GroupBy(f => $"{f.Title}|{f.Year}").Select(g => g.OrderByDescending(f => f.Date).First())
            .OrderByDescending(f => Math.Abs(f.Rating!.Value - 3)).ThenByDescending(f => f.Date)
            .Select(f => $"{f.Title} ({f.Year}): {f.Rating:0.#}")
            .ToList();
        return new LetterboxdTaste(watched, liked, disliked, watchlist, watchlist.Select(m => m.ItemId).ToHashSet(), rated);
    }

    /// <summary>Watchlist films move up; films close to ones they disliked move down.</summary>
    private static double LetterboxdNudge(MovieMetadata movie, LetterboxdTaste lb, Func<MovieMetadata, MovieMetadata, double> similar)
    {
        var nudge = lb.WatchlistIds.Contains(movie.ItemId) ? 0.25 : 0;
        if (lb.Disliked.Count > 0 && movie.IsClassified)
            nudge -= 0.25 * lb.Disliked.Max(d => similar(d, movie));
        return nudge;
    }

    /// <summary>What makes two library entries the same film: IMDb id, or else title and year.</summary>
    private static string Identity(MovieMetadata m) =>
        !string.IsNullOrWhiteSpace(m.ImdbId) ? m.ImdbId! : $"{m.Title.Trim().ToLowerInvariant()}|{m.ReleaseYear}";

    // ---------- scoring ----------

    internal static bool IsAvoided(MovieMetadata movie, BriefProfile brief) =>
        movie.SubcategorySet.Items.Any(s => brief.AvoidSubcategories.Contains(s, StringComparer.OrdinalIgnoreCase))
        || (movie.IsSeries && brief.AvoidSeriesKinds is { Count: > 0 } avoidKinds && movie.SeriesKindSet.Items.Any(k => avoidKinds.Contains(k, StringComparer.OrdinalIgnoreCase)))
        || movie.MoodSet.Items.Any(s => brief.AvoidMoods.Contains(s, StringComparer.OrdinalIgnoreCase))
        || movie.ContentNoteList.Any(c => brief.AvoidContent.Contains(c, StringComparer.OrdinalIgnoreCase))
        || (movie.Ending is { } ending && brief.AvoidEndings.Contains(ending, StringComparer.OrdinalIgnoreCase))
        // A series' running time is one episode's: the limit is for films
        || (!movie.IsSeries && brief.MaxMinutes is { } max && movie.Minutes is { } minutes && minutes > max + 5)
        // Years they rule out; a series counts by its last year for "nothing before", its first for "nothing after"
        || (brief.MinYear is { } minYear && (movie.EndYear ?? movie.ReleaseYear) is { } last && last < minYear)
        || (brief.MaxYear is { } maxYear && movie.ReleaseYear is { } first && first > maxYear)
        // Wanting newer films rules out the old ones (over 30 years; a series by its latest year)
        || Eras.TooOld(brief.Era, movie.EndYear ?? movie.ReleaseYear, DateTime.UtcNow.Year);

    private static double Position(int i) => i == 0 ? 1.0 : i == 1 ? 0.75 : 0.6;

    /// <summary>How well a movie fits the brief, 0..1. Each liked tag counts by its weight, relative to the heaviest one.</summary>
    internal static double BriefScore(MovieMetadata movie, BriefProfile brief)
    {
        var same = StringComparer.OrdinalIgnoreCase;
        double top = brief.TopWeight;
        double subcategory = 0;
        var subs = movie.SubcategorySet.Items;
        for (var i = 0; i < subs.Count; i++)
        {
            if (!brief.Subcategories.Contains(subs[i], same)) continue;
            subcategory = Math.Max(subcategory, Position(i) * brief.WeightOf(subs[i]) / top);
        }

        // Moods: the weights of the moods it has, against the two heaviest moods they want
        var moodWanted = brief.Moods.Select(brief.WeightOf).OrderByDescending(w => w).Take(2).Sum();
        var moodHits = movie.MoodSet.Items.Where(m => brief.Moods.Contains(m, same)).Sum(brief.WeightOf);
        var mood = moodWanted == 0 ? 0 : Math.Min(1.0, moodHits / (double)moodWanted);

        var themeHits = movie.ThemeSet.Items.Count(t => brief.Themes.Any(b => t.Contains(b, StringComparison.OrdinalIgnoreCase) || b.Contains(t, StringComparison.OrdinalIgnoreCase)));
        var theme = Math.Min(1.0, themeHits / 2.0);

        // Keywords also match what it's based on and where and when it's set ("japan", "1970s", "true story")
        var facts = $"{movie.BasedOn} {movie.SettingEra} {movie.SettingPlace} {movie.Countries}".ToLowerInvariant();
        var keywordHits = movie.KeywordSet.Items.Count(k => brief.Keywords.Contains(k, same))
            + brief.Keywords.Count(k => k.Length > 2 && facts.Contains(k.ToLowerInvariant()));
        var keyword = Math.Min(1.0, keywordHits / 2.0);

        // Where it's from: its original language, or a country it was made in (the first one most)
        var wantsOrigin = brief.Countries.Count + brief.Languages.Count > 0;
        double origin = 0;
        if (wantsOrigin)
        {
            var countries = BecauseRow.Countries(movie);
            for (var i = 0; i < countries.Count; i++)
                if (brief.Countries.FirstOrDefault(c => same.Equals(c, countries[i])) is { } country)
                    origin = Math.Max(origin, (i == 0 ? 1.0 : 0.6) * brief.WeightOf(country) / top);
            if (Origins.Language(movie.OriginalLanguage) is { } language && brief.Languages.Contains(language, same))
                origin = Math.Max(origin, brief.WeightOf(language) / top);
        }

        // Small extras: the pacing and occasion they asked for, and Oscars when they like award winners
        var extra = 0.0;
        if (movie.Pacing is { } pace && brief.Pacing.Contains(pace, same)) extra += 0.05;
        if (brief.Occasions.Count > 0 && movie.OccasionList.Any(o => brief.Occasions.Contains(o, same))) extra += 0.05;
        if (brief.Awarded) extra += movie.OscarWins > 0 ? 0.08 : movie.OscarNominations > 0 ? 0.04 : 0;
        // A series of a kind they asked for (sitcoms, procedurals…)
        if (movie.IsSeries && brief.SeriesKinds is { Count: > 0 } kinds && movie.SeriesKindSet.Items.Any(k => kinds.Contains(k, same))) extra += 0.15;

        // When it was made: a series by its latest year for "newer", as it may still be running
        double era = 0;
        if (brief.Era is { } wanted)
        {
            var year = wanted == "newer" && movie.IsSeries ? movie.EndYear ?? movie.ReleaseYear : movie.ReleaseYear;
            era = Eras.Fit(wanted, year, DateTime.UtcNow.Year) * brief.WeightOf(wanted) / top;
        }

        // Shares of the fit; where from and when made only count when asked for
        double fit = subcategory * 0.5 + mood * 0.25 + theme * 0.15 + keyword * 0.10, shares = 1.0;
        if (wantsOrigin) { fit += origin * 0.20; shares += 0.20; }
        if (brief.Era is not null) { fit += era * 0.15; shares += 0.15; }
        return Math.Min(1.0, fit / shares + extra);
    }

    /// <summary>What they want less of ("less action"): taken off the fit, up to 0.35. Unlike avoids, the film stays.</summary>
    internal static double LessPenalty(MovieMetadata movie, BriefProfile brief)
    {
        if (brief.LessSubcategories.Count + brief.LessMoods.Count == 0) return 0;
        var same = StringComparer.OrdinalIgnoreCase;
        double penalty = 0;
        var subs = movie.SubcategorySet.Items;
        for (var i = 0; i < subs.Count; i++)
            if (brief.LessSubcategories.Contains(subs[i], same)) penalty = Math.Max(penalty, 0.25 * Position(i));
        penalty += 0.08 * movie.MoodSet.Items.Count(m => brief.LessMoods.Contains(m, same));
        return Math.Min(0.35, penalty);
    }

    /// <param name="history">What they watched, each with how much it counts (a film 1, a series up to 1).</param>
    internal static double HistoryScore(MovieMetadata movie, List<(MovieMetadata Title, double Weight)> history, Func<MovieMetadata, MovieMetadata, double> similar)
    {
        if (history.Count == 0 || !movie.IsClassified) return 0;
        // Average of the three closest watches: one strong match counts, but not alone
        var best = history.Select(h => similar(h.Title, movie) * h.Weight).OrderByDescending(s => s).Take(3).ToList();
        return best.Average();
    }

    private static double Score(MovieMetadata movie, BriefProfile? brief, List<(MovieMetadata Title, double Weight)> history,
        Func<MovieMetadata, MovieMetadata, double> similar, Func<MovieMetadata, double> briefFit)
    {
        var hasBrief = brief is { IsEmpty: false };
        var hasHistory = history.Count > 0;
        var quality = Quality(movie);
        var briefShare = Math.Clamp(Settings.BriefWeight, 0, 100) / 100.0;

        if (hasBrief && hasHistory)
            return briefFit(movie) * 0.85 * briefShare + HistoryScore(movie, history, similar) * 0.85 * (1 - briefShare) + quality * 0.15;
        if (hasBrief) return briefFit(movie) * 0.80 + quality * 0.20;
        if (hasHistory) return HistoryScore(movie, history, similar) * 0.80 + quality * 0.20;
        // Nothing known: well-regarded films, a little preference for newer additions
        var freshness = Math.Max(0, 1 - (DateTime.UtcNow - movie.DateAdded).TotalDays / 365.0);
        return quality * 0.85 + freshness * 0.15;
    }

    /// <summary>
    /// Safe picks lean on acclaim; discoveries lean on films few people know (TMDB
    /// popularity: blockbusters are in the hundreds, obscure films below 1).
    /// </summary>
    private static double Quality(MovieMetadata movie)
    {
        var acclaim = Math.Clamp(movie.Acclaim / 10.0, 0, 1);
        var discovery = Math.Clamp(Settings.Discovery, 0, 100) / 100.0;
        var obscurity = movie.Popularity > 0 ? 1 - Math.Clamp(Math.Log10(movie.Popularity + 1) / 2.0, 0, 1) : 0.5;
        // Discoveries still need to be good: acclaim never drops below half the weight
        // An Oscar is a mark of quality for anyone
        var oscar = movie.OscarWins > 0 ? 0.04 : movie.OscarNominations > 0 ? 0.02 : 0;
        return acclaim * (1 - 0.5 * discovery) + obscurity * 0.5 * discovery + oscar;
    }

    /// <summary>New arrivals move up; last time's picks move down.</summary>
    private static double TuningNudge(MovieMetadata movie, HashSet<Guid> shownBefore)
    {
        var nudge = 0.0;
        var days = (DateTime.UtcNow - movie.DateAdded).TotalDays;
        if (days < 30)
        {
            var strength = Settings.NewArrivals switch { "lots" => 0.15, "some" => 0.06, _ => 0 };
            nudge += strength * (1 - days / 30);
        }
        if (shownBefore.Contains(movie.ItemId))
            nudge -= Settings.Rotation switch { "high" => 0.2, "medium" => 0.07, _ => 0 };
        return nudge;
    }

    private async Task<HashSet<Guid>> LastPicksAsync(Guid userId, CancellationToken cancellationToken)
    {
        await using var db = _database.Open();
        var rows = await db.Playlists.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.Items).ToListAsync(cancellationToken);
        return rows.SelectMany(r => r.Split(',', StringSplitOptions.RemoveEmptyEntries)).Select(x => Guid.TryParse(x, out var g) ? g : Guid.Empty).ToHashSet();
    }

    /// <summary>Takes the best-scored movies, but no first-subcategory may fill more than its share (Variety).</summary>
    private static List<MovieMetadata> Diversify(IEnumerable<MovieMetadata> ranked, int size)
    {
        var share = Settings.Variety switch { "low" => 0.4, "high" => 0.15, _ => 0.25 };
        var cap = Math.Max(3, (int)(size * share));
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var result = new List<MovieMetadata>();
        var overflow = new List<MovieMetadata>();
        foreach (var movie in ranked)
        {
            if (result.Count >= size) break;
            var key = movie.SubcategorySet.Items.FirstOrDefault() ?? "";
            var count = counts.GetValueOrDefault(key);
            if (key.Length > 0 && count >= cap) { overflow.Add(movie); continue; }
            counts[key] = count + 1;
            result.Add(movie);
        }
        foreach (var movie in overflow)
        {
            if (result.Count >= size) break;
            result.Add(movie);
        }
        return result;
    }

    // ---------- AI choice ----------

    private async Task<List<Guid>> AskAiAsync(
        UserProfile user, BriefProfile? brief, List<MovieMetadata> history, List<SeriesWatch> series, LetterboxdTaste lb, List<MovieMetadata> shortlist, int count, bool forSeries, CancellationToken cancellationToken)
    {
        if (!Settings.HasAiKey) throw new InvalidOperationException("no AI key set");

        var prompt = new StringBuilder();
        var noun = forSeries ? "TV series" : "movies";
        prompt.AppendLine($"Pick {count} {noun} for one viewer from the numbered list below, best first.");
        prompt.AppendLine();
        prompt.AppendLine("About the viewer (written by the person who runs the media server; the most important signal):");
        prompt.AppendLine(string.IsNullOrWhiteSpace(user.Brief) ? "(nothing written)" : user.Brief.Trim());
        if (brief is not null)
        {
            var strong = brief.Subcategories.Concat(brief.Moods).Concat(brief.Countries).Where(t => brief.WeightOf(t) == BriefProfile.Strong).ToList();
            var weak = brief.Subcategories.Concat(brief.Moods).Where(t => brief.WeightOf(t) == BriefProfile.Weak).ToList();
            var less = brief.LessSubcategories.Concat(brief.LessMoods).ToList();
            if (brief.Era is { } era && brief.WeightOf(era) == BriefProfile.Strong) strong.Add(era == "newer" ? "newer films" : era == "older" ? "older films" : $"films made {era}");
            if (strong.Count > 0) prompt.AppendLine($"Matters most: {string.Join(", ", strong)}.");
            if (weak.Count > 0) prompt.AppendLine($"Only a little: {string.Join(", ", weak)}.");
            if (less.Count > 0) prompt.AppendLine($"Fewer of these (fine now and then): {string.Join(", ", less)}.");
        }
        prompt.AppendLine();
        prompt.AppendLine(history.Count == 0
            ? "Recently finished: nothing yet."
            : "Recently finished, newest first (a shared TV may also show others' viewing; trust the description above more):");
        foreach (var movie in history.Take(25)) prompt.AppendLine($"- {movie.Title} ({movie.ReleaseYear})");
        if (series.Count > 0)
        {
            prompt.AppendLine();
            prompt.AppendLine(forSeries
                ? "TV series they watched, newest first (\"finished\" = all or most of it; otherwise how many episodes):"
                : "TV series they watched, newest first (\"finished\" = all or most of it; otherwise how many episodes). They say what they enjoy; only films are picked:");
            foreach (var watch in series.Take(15)) prompt.AppendLine("- " + SeriesTaste.Line(watch));
        }
        if (lb.RatedTitles.Count > 0)
        {
            prompt.AppendLine();
            prompt.AppendLine("Their own Letterboxd ratings (reliable; 5 = loved, 1 = hated):");
            foreach (var line in lb.RatedTitles.Take(30)) prompt.AppendLine("- " + line);
        }
        prompt.AppendLine();
        prompt.AppendLine(forSeries
            ? "Candidates (series they haven't started):"
            : "Candidates (★ = on their Letterboxd watchlist, a strong hint they want to see it):");
        for (var i = 0; i < shortlist.Count; i++) prompt.AppendLine($"{i + 1}. {(lb.WatchlistIds.Contains(shortlist[i].ItemId) ? "★ " : "")}{Line(shortlist[i])}");
        prompt.AppendLine();
        var lean = Settings.Discovery switch
        {
            < 34 => $"lean towards well-known, highly regarded {noun}",
            > 66 => "lean towards lesser-known gems they probably haven't heard of",
            _ => $"mix well-known and lesser-known {noun}",
        };
        var variety = Settings.Variety switch
        {
            "low" => "staying close to what they love is fine",
            "high" => $"spread the picks over many different kinds of {(forSeries ? "series" : "film")}",
            _ => "avoid near-duplicates (several films of one franchise or the same niche)",
        };
        var first = Settings.BriefWeight >= 50 ? "follow the description first" : "follow what they actually watched first, the description second";
        prompt.AppendLine($"Rules: {first}; {lean}; {variety}; never invent numbers.");
        prompt.AppendLine($@"Answer with ONLY a JSON object: {{""picks"": [numbers from the list, {count} of them, best first]}}");

        var system = $"You are a thoughtful {(forSeries ? "TV" : "film")} curator choosing for one specific person. Output only JSON.";
        string response;
        var started = DateTime.UtcNow;
        using (Activity.Begin($"Picking for {user.Name}: waiting for the AI"))
            response = await _ai.GetProvider().ChatAsync(prompt.ToString(), system, cancellationToken);
        _logger.LogInformation("AI picked {Kind} for {User} in {Seconds}s", forSeries ? "series" : "films", user.Name, (int)(DateTime.UtcNow - started).TotalSeconds);
        var json = BriefInterpreter.ExtractJson(response) ?? throw new InvalidOperationException("no JSON in the AI answer");

        using var document = JsonDocument.Parse(json);
        var picks = new List<Guid>();
        if (document.RootElement.TryGetProperty("picks", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var value in array.EnumerateArray())
            {
                if (!value.TryGetInt32(out var number) || number < 1 || number > shortlist.Count) continue;
                var id = shortlist[number - 1].ItemId;
                if (!picks.Contains(id)) picks.Add(id);
                if (picks.Count >= count) break;
            }
        }
        if (picks.Count == 0) throw new InvalidOperationException("the AI answer had no usable picks");
        return picks;
    }

    private static string SeriesLine(MovieMetadata m)
    {
        var tags = string.Join(", ", m.SeriesKindSet.Items.Take(2).Concat(m.SubcategorySet.Items).Concat(m.MoodSet.Items).Take(5));
        var plot = (m.Plot ?? "").Replace('\n', ' ');
        if (plot.Length > 140) plot = plot[..140] + "…";
        var facts = new List<string>();
        if (m.Seasons is { } n) facts.Add($"{n} season{(n == 1 ? "" : "s")}");
        if (m.Format is { } format) facts.Add(format);
        if (string.Equals(m.Status, "Continuing", StringComparison.OrdinalIgnoreCase)) facts.Add("still running");
        if (m.ImdbRating is { } imdb) facts.Add($"IMDb {imdb:0.0}");
        return $"{m.Title} ({Ai.ClassificationPrompt.Aired(m)}) [{tags}]{(facts.Count > 0 ? " (" + string.Join(", ", facts) + ")" : "")} {plot}";
    }

    private static string Line(MovieMetadata m)
    {
        if (m.IsSeries) return SeriesLine(m);
        var tags = string.Join(", ", m.SubcategorySet.Items.Concat(m.MoodSet.Items).Take(5));
        var plot = (m.Plot ?? "").Replace('\n', ' ');
        if (plot.Length > 140) plot = plot[..140] + "…";
        var facts = new List<string>();
        if (m.Minutes is { } min) facts.Add($"{min} min");
        if (m.OscarWins > 0) facts.Add($"won {m.OscarWins} Oscar{(m.OscarWins == 1 ? "" : "s")}");
        else if (m.OscarNominations > 0) facts.Add("Oscar-nominated");
        if (m.CollectionName is { } series) facts.Add($"part of {series}");
        if (m.LbRating is { } lb && m.LbCount >= 100) facts.Add($"Letterboxd {lb:0.0}/5");
        return $"{m.Title} ({m.ReleaseYear}) [{tags}]{(facts.Count > 0 ? " (" + string.Join(", ", facts) + ")" : "")} {plot}";
    }
}
