using Microsoft.EntityFrameworkCore;
using Pickyfin.Server.Curation;
using Pickyfin.Server.Data;
using Pickyfin.Server.Jellyfin;
using Pickyfin.Server.Library;

namespace Pickyfin.Server.Worker;

/// <summary>
/// The background loop. Every few minutes it:
/// - syncs the library (every 6 hours, or when asked)
/// - picks up new Jellyfin users
/// - refreshes a user's picks when they're due: asked for, brief changed, a new
///   finished movie, or older than the refresh interval
/// </summary>
public sealed class RefreshService : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan LibraryInterval = TimeSpan.FromHours(6);

    private readonly JellyfinClient _jellyfin;
    private readonly Database _database;
    private readonly LibrarySync _library;
    private readonly BriefInterpreter _briefs;
    private readonly Curator _curator;
    private readonly PlaylistWriter _writer;
    private readonly Letterboxd.LetterboxdSync _letterboxd;
    private readonly ILogger<RefreshService> _logger;
    private readonly Library.WebSweep _sweep;
    private readonly SecondOpinion _secondOpinion;
    private readonly Rescan _rescan;
    private readonly MovieStore _store;
    private readonly MovieClassifier _classifier;
    private readonly OmdbScores _omdb;
    private readonly TmdbDetails _tmdb;
    private readonly LetterboxdRatings _lbRatings;
    private readonly Meaning _meaning;
    private readonly TvData _tvData;
    private readonly Charts _charts;
    private readonly SemaphoreSlim _wake = new(0);
    private bool _librarySyncRequested = true;

    public RefreshService(JellyfinClient jellyfin, Database database, LibrarySync library, BriefInterpreter briefs,
        Curator curator, PlaylistWriter writer, Letterboxd.LetterboxdSync letterboxd, Library.WebSweep sweep, SecondOpinion secondOpinion, MovieClassifier classifier, Rescan rescan, MovieStore store, OmdbScores omdb, TmdbDetails tmdb, Meaning meaning, LetterboxdRatings lbRatings, TvData tvData, Charts charts, ILogger<RefreshService> logger)
    {
        _jellyfin = jellyfin;
        _database = database;
        _library = library;
        _briefs = briefs;
        _curator = curator;
        _writer = writer;
        _letterboxd = letterboxd;
        _logger = logger;
        _sweep = sweep;
        _secondOpinion = secondOpinion;
        _rescan = rescan;
        _store = store;
        _classifier = classifier;
        _omdb = omdb;
        _tmdb = tmdb;
        _lbRatings = lbRatings;
        _meaning = meaning;
        _tvData = tvData;
        _charts = charts;
    }

    public string State { get; private set; } = "Starting";
    public string? LastError { get; private set; }
    public DateTime? LastErrorAt { get; private set; }

    /// <summary>Run the loop now instead of waiting for the next tick.</summary>
    public void Wake(bool syncLibrary = false)
    {
        if (syncLibrary) _librarySyncRequested = true;
        if (_wake.CurrentCount == 0) _wake.Release();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await LogStartupAsync(stoppingToken);
        const string turn = "";
        Jobs.Ensure("library", "Library sync", turn);
        Jobs.Ensure("tagging", "Describing films and series", turn);
        Jobs.Ensure("second", "Second opinion", turn);
        Jobs.Ensure("sweep", "Looking up the whole library", turn);
        Jobs.Ensure("picks", "Rows for each person", turn);
        Jobs.Ensure("rescan", "Re-checking everything", turn);
        Jobs.Ensure(OmdbScores.Key, OmdbScores.Title, turn);
        Jobs.Ensure(LetterboxdRatings.Key, LetterboxdRatings.Title, turn);
        Jobs.Ensure(TmdbDetails.Key, TmdbDetails.Title, turn);
        Jobs.Ensure(Meaning.Key, Meaning.Title, turn);
        Jobs.Ensure(TvData.Key, TvData.Title, turn);
        Jobs.Ensure(Charts.Key, Charts.Title, turn);
        await QueueOutdatedAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
                LastError = null;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception error)
            {
                LastError = error.Message;
                LastErrorAt = DateTime.UtcNow;
                _logger.LogError("Refresh failed: {Error}", error.Message);
            }
            if (_jellyfin.IsConfigured) State = "Idle";
            await _wake.WaitAsync(Tick, stoppingToken);
        }
    }

    private async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        if (!_jellyfin.IsConfigured)
        {
            State = "Waiting for the Jellyfin address and API key";
            return;
        }

        if (_librarySyncRequested || _library.LastSync is null || DateTime.UtcNow - _library.LastSync > LibraryInterval)
        {
            State = "Syncing and classifying the library";
            Jobs.Running("library", "Library sync", "Reading Jellyfin");
            _librarySyncRequested = false;
            var started = DateTime.UtcNow;
            _logger.LogInformation("Library sync started");
            try { await _library.SyncAsync(cancellationToken); }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _librarySyncRequested = true; // try again at the next tick
                Jobs.Idle("library", "Library sync", $"Failed: {Jobs.Short(error.Message)}", DateTime.UtcNow + Tick, error: true);
                throw;
            }
            _logger.LogInformation("Library sync finished in {Duration}", Pretty(DateTime.UtcNow - started));
            Jobs.Idle("library", "Library sync", "Done", DateTime.UtcNow + LibraryInterval);

            // New movies may now match someone's Letterboxd films
            await using var db = _database.Open();
            foreach (var userId in await db.Letterboxd.Select(f => f.UserId).Distinct().ToListAsync(cancellationToken))
                await _letterboxd.MatchAsync(userId, cancellationToken);
        }

        State = "Checking users";
        await SyncUsersAsync(cancellationToken);
        LastError = null; // Jellyfin answered: an earlier connection problem is over, no need to wait for the end of the round

        List<UserProfile> users;
        await using (var db = _database.Open())
            users = await db.Users.AsNoTracking().OrderBy(u => u.Name).ToListAsync(cancellationToken);

        foreach (var user in users)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!user.Enabled) continue;
            try
            {
                await RefreshIfDueAsync(user, cancellationToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _logger.LogError("Picks for {User} failed: {Error}", user.Name, error.Message);
                await UpdateAsync(user.UserId, u => u.LastResult = "Failed: " + error.Message, cancellationToken);
            }
        }

        Jobs.Idle("picks", "Rows for each person", "Up to date", DateTime.UtcNow + Tick);

        // Real scores from OMDb, a batch per round up to the daily number
        State = "Fetching scores";
        try { await _omdb.RunAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("OMDb scores paused: {Error}", error.Message);
            Jobs.Idle(OmdbScores.Key, OmdbScores.Title, $"Failed: {Jobs.Short(error.Message)}", DateTime.UtcNow + Tick, error: true);
        }

        // Letterboxd ratings and reviews from a letterboxd-collector service, read every few hours
        State = "Reading Letterboxd ratings";
        try { await _lbRatings.RunAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("Letterboxd ratings paused: {Error}", error.Message);
            Jobs.Idle(LetterboxdRatings.Key, LetterboxdRatings.Title, $"Failed: {Jobs.Short(error.Message)}", DateTime.UtcNow + TimeSpan.FromMinutes(30), error: true);
        }

        // Series and crowd links from TMDB
        State = "Fetching series and related films";
        try { await _tmdb.RunAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("TMDB details paused: {Error}", error.Message);
            Jobs.Idle(TmdbDetails.Key, TmdbDetails.Title, $"Failed: {Jobs.Short(error.Message)}", DateTime.UtcNow + Tick, error: true);
        }

        // Matching by meaning: descriptions and films become vectors, a batch per round
        State = "Matching films by meaning";
        try { await _meaning.RunAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("Matching by meaning paused: {Error}", error.Message);
            Jobs.Idle(Meaning.Key, Meaning.Title, $"Failed: {Jobs.Short(error.Message)}", DateTime.UtcNow + Tick, error: true);
        }

        // What the TV app reads from Jellyfin: related titles and scores, per user
        State = "Writing data for the TV app";
        // Letterboxd lists and charts for the shelves, once a day
        try { await _charts.RunAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("Lists and charts: {Error}", error.Message);
        }
        try { await _tvData.RunAsync(users, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("TV app data paused: {Error}", error.Message);
            Jobs.Idle(TvData.Key, TvData.Title, $"Failed: {Jobs.Short(error.Message)}", DateTime.UtcNow + Tick, error: true);
        }

        // Tagging that stopped on an error tries again on its own, not only at the next library sync;
        // films queued to be described again, and series not described yet, go 8 calls per round
        if (ServerSettings.Current.HasAiKey && (MovieClassifier.RetryAt ?? DateTime.MinValue) <= DateTime.UtcNow)
        {
            var queued = await _store.CountRedoAsync(cancellationToken) + await _store.CountUntaggedSeriesAsync(cancellationToken);
            if (MovieClassifier.RetryAt is not null || queued > 0)
            {
                State = "Describing films and series";
                await _classifier.ClassifyPendingMoviesAsync(cancellationToken, maxBatches: queued > 0 ? 8 : null);
            }
        }

        // Second opinion: a round of up to 8 calls per tick, after the picks; pauses itself after errors
        State = "Second opinion";
        try { await _secondOpinion.CheckPendingAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("Second opinion failed: {Error}", error.Message);
        }

        // Last, so picks never wait for it: a few more films looked up on the web
        State = "Looking up films on the web";
        try { await _sweep.RunAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("Library lookup paused: {Error}", error.Message);
        }

        // Step 4: a few films re-checked each round, spread over the chosen months
        State = "Re-checking films";
        try { await _rescan.RunAsync(cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("Re-check paused: {Error}", error.Message);
        }
    }

    /// <summary>One block at start-up saying what this server runs with, and whether it can reach Jellyfin.</summary>
    private async Task LogStartupAsync(CancellationToken cancellationToken)
    {
        var s = ServerSettings.Current;
        var build = Environment.GetEnvironmentVariable("PICKYFIN_VERSION") ?? "dev";
        _logger.LogInformation("Pickyfin Server {Version} starting", build.Length == 40 ? build[..7] : build);

        if (!_jellyfin.IsConfigured)
        {
            _logger.LogWarning("Jellyfin: not configured. Set JELLYFIN_URL and JELLYFIN_API_KEY on the container.");
        }
        else
        {
            try
            {
                var (name, version) = await _jellyfin.GetServerInfoAsync(cancellationToken);
                _logger.LogInformation("Jellyfin: connected to \"{Name}\" ({Version}) at {Url}", name, version, s.JellyfinUrl);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _logger.LogError("Jellyfin: can't reach {Url}: {Error}", s.JellyfinUrl, error.Message);
            }
        }

        _logger.LogInformation(!s.HasAiKey
            ? "AI: no key set yet (Settings → AI)"
            : $"AI: {s.AIProvider}, picking with {s.ChatModel}, tagging with {(s.ClassificationModelsAuto ? "the most used free models this week" : string.Join(" → ", ServerSettings.Chain(s.ClassificationModels, s.ClassificationModel)))}");
        _logger.LogInformation("TMDB keywords: {State}", string.IsNullOrWhiteSpace(s.TmdbApiKey) ? "off (no key)" : "on");
        _logger.LogInformation("Rows: Recommended for you + {Because} Because You Watched, {Picks} titles each, fresh at least every {Hours} h; {Excluded} librar{Plural} switched off",
            s.BecauseRows, s.PicksPerRow, s.RefreshHours, s.ExcludedLibraries.Count, s.ExcludedLibraries.Count == 1 ? "y" : "ies");
        _logger.LogInformation("Series: {Rows}; series count {SeriesWeight} of 100 for films, films count {FilmsWeight} of 100 for series",
            s.SeriesRecommendations ? $"rows of their own (Series for you + {s.BecauseRows} Because You Watched, kept here; the TV app doesn't show them yet)" : "no rows of their own (only taste)",
            s.SeriesWeight, s.FilmsForSeriesWeight);

        await using var db = _database.Open();
        var users = await db.Users.AsNoTracking().ToListAsync(cancellationToken);
        var on = users.Where(u => u.Enabled).Select(u => u.Name).OrderBy(n => n).ToList();
        _logger.LogInformation("Users: {On} of {Total} switched on{Names}", on.Count, users.Count, on.Count > 0 ? ": " + string.Join(", ", on) : "");
    }

    private async Task SyncUsersAsync(CancellationToken cancellationToken)
    {
        var jellyfinUsers = await _jellyfin.GetUsersAsync(cancellationToken);
        await using var db = _database.Open();
        var known = await db.Users.ToDictionaryAsync(u => u.UserId, cancellationToken);
        foreach (var user in jellyfinUsers)
        {
            if (known.TryGetValue(user.Id, out var profile))
            {
                profile.Name = user.Name;
            }
            else
            {
                // Off until the admin switches them on: no playlists, no AI cost
                db.Users.Add(new UserProfile { UserId = user.Id, Name = user.Name, Enabled = false });
                _logger.LogInformation("New user {User}", user.Name);
            }
        }

        // Users deleted in Jellyfin: forget them and everything kept for them (their playlists went with them).
        // Never on an empty list: that's a failed read, not everyone deleted.
        var current = jellyfinUsers.Select(u => u.Id).ToHashSet();
        var gone = jellyfinUsers.Count == 0 ? new() : known.Values.Where(u => !current.Contains(u.UserId)).ToList();
        if (gone.Count > 0)
        {
            var ids = gone.Select(u => u.UserId).ToList();
            db.Users.RemoveRange(gone);
            db.Playlists.RemoveRange(db.Playlists.Where(p => ids.Contains(p.UserId)));
            db.Pins.RemoveRange(db.Pins.Where(p => ids.Contains(p.UserId)));
            db.Letterboxd.RemoveRange(db.Letterboxd.Where(f => ids.Contains(f.UserId)));
            _logger.LogInformation("Removed user(s) deleted in Jellyfin: {Users}", string.Join(", ", gone.Select(u => u.Name)));
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// After a new tag set (new moods, content notes, scores…), every film described with the old one
    /// is queued to be described again with everything known, a few calls per round. Films you
    /// edited or marked as checked are left alone.
    /// </summary>
    private async Task QueueOutdatedAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = _database.Open();
            var count = await db.Movies
                .Where(m => m.IsClassified && !m.ManuallyEdited && !m.Verified && !m.RedoDescribe && m.VocabularyVersion > 0 && m.VocabularyVersion < Library.ClassificationVocabulary.Version)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.RedoDescribe, true), cancellationToken);
            if (count == 0) return;
            var settings = ServerSettings.Current.Clone();
            settings.RedoDescribeTotal = await db.Movies.CountAsync(m => m.RedoDescribe && !m.ManuallyEdited, cancellationToken);
            ServerSettings.Save(settings);
            _logger.LogInformation("New tag set: {Count} titles queued to be described again, 160 per round", count);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("Couldn't queue titles for the new tag set: {Error}", error.Message);
        }
    }

    /// <summary>
    /// The person's Letterboxd watchlist as its own row: films in the library, most recently added
    /// to the watchlist first, without the ones already watched (on Letterboxd; the TV app also
    /// hides films played in Jellyfin). Null when Letterboxd is off or nothing matches.
    /// </summary>
    private async Task<PickRow?> WatchlistRowAsync(UserProfile user, CancellationToken cancellationToken)
    {
        if (!user.UseLetterboxd) return null;
        await using var db = _database.Open();
        var films = await db.Letterboxd.AsNoTracking().Where(f => f.UserId == user.UserId).ToListAsync(cancellationToken);
        var watched = films.Where(f => f.Kind == "watched" && f.ItemId is not null).Select(f => f.ItemId!.Value).ToHashSet();
        var ids = films.Where(f => f.Kind == "watchlist" && f.ItemId is { } id && !watched.Contains(id))
            .OrderByDescending(f => f.Date ?? DateTime.MinValue)
            .Select(f => f.ItemId!.Value).Distinct().Take(200).ToList();
        return ids.Count == 0 ? null : new PickRow("watchlist", Curator.WatchlistName, ids);
    }

    private async Task RefreshIfDueAsync(UserProfile user, CancellationToken cancellationToken)
    {
        // Letterboxd: feed and links twice a day; new films mean fresh picks
        var letterboxdNews = false;
        if (user.UseLetterboxd && Letterboxd.LetterboxdSync.HasOnlineSource(user)
            && (user.LetterboxdSynced is null || DateTime.UtcNow - user.LetterboxdSynced > TimeSpan.FromHours(12)))
        {
            State = $"Reading Letterboxd for {user.Name}";
            letterboxdNews = await _letterboxd.SyncAsync(user, cancellationToken) > 0;
        }

        var lastPlayed = await _jellyfin.GetLastPlayedAsync(user.UserId, cancellationToken);
        var briefChanged = (user.Brief ?? "") != (user.BriefProfileFor ?? "")
            // Descriptions read before the newer fields (running time, endings, what they want in plain words) are read once more
            || (!string.IsNullOrWhiteSpace(user.Brief) && Curation.BriefProfile.FromJson(user.BriefProfile) is { LookingFor: null } or { SeriesKinds: null } or { Version: < Curation.BriefProfile.CurrentVersion });
        var newWatch = lastPlayed is not null && lastPlayed != user.LastSeenPlay;
        var stale = user.LastRefresh is null || DateTime.UtcNow - user.LastRefresh > TimeSpan.FromHours(Math.Max(1, ServerSettings.Current.RefreshHours));

        // Series: never a refresh per episode (that would be an AI call each time), only when a
        // series is started (it leaves "Series for you") or moves up a level (now counts, or
        // finished). Episodes are read only when the latest one changed.
        var seriesNews = false;
        DateTime? lastEpisode = user.LastSeenEpisode;
        var seriesLevels = user.SeriesLevels;
        if (ServerSettings.Current.SeriesWeight > 0 || ServerSettings.Current.SeriesRecommendations)
        {
            lastEpisode = await _jellyfin.GetLastPlayedAsync(user.UserId, cancellationToken, "Episode");
            if (lastEpisode is not null && lastEpisode != user.LastSeenEpisode)
            {
                seriesLevels = SeriesTaste.Signature(await _curator.SeriesWatchedAsync(user, cancellationToken, all: true));
                seriesNews = seriesLevels != (user.SeriesLevels ?? "");
            }
        }

        if (!user.RefreshRequested && !briefChanged && !newWatch && !stale && !letterboxdNews && !seriesNews)
        {
            if (lastEpisode != user.LastSeenEpisode)
                await UpdateAsync(user.UserId, u => { u.LastSeenEpisode = lastEpisode; u.SeriesLevels = seriesLevels; }, cancellationToken);
            return;
        }

        State = $"Picking for {user.Name}";
        Jobs.Running("picks", "Rows for each person", $"Picking for {user.Name}");
        _logger.LogInformation("Refreshing picks for {User} ({Reason})", user.Name,
            user.RefreshRequested ? "asked" : briefChanged ? "brief changed" : newWatch ? "new watch" : letterboxdNews ? "new on Letterboxd" : seriesNews ? "series watched further" : "scheduled");

        var profile = BriefProfile.FromJson(user.BriefProfile);
        if (briefChanged)
        {
            // The admin's own changes to the tags stay when the description is read again
            var adjusted = profile?.Adjusted;
            profile = string.IsNullOrWhiteSpace(user.Brief) ? null : await _briefs.InterpretAsync(user.Brief, cancellationToken);
            if (profile is not null && adjusted is { Count: > 0 }) profile.Adjusted = adjusted;
            await UpdateAsync(user.UserId, u =>
            {
                u.BriefProfile = profile?.ToJson();
                u.BriefProfileFor = user.Brief ?? "";
            }, cancellationToken);
        }

        var result = await _curator.CurateAsync(user, profile?.Effective(), cancellationToken);
        var rows = result.Rows.ToList();
        if (await WatchlistRowAsync(user, cancellationToken) is { } watchlist) rows.Add(watchlist);
        await _writer.WriteAsync(user.UserId, rows, cancellationToken);

        await UpdateAsync(user.UserId, u =>
        {
            u.LastRefresh = DateTime.UtcNow;
            u.LastSeenPlay = lastPlayed;
            u.LastSeenEpisode = lastEpisode;
            u.SeriesLevels = seriesLevels;
            u.RefreshRequested = false;
            u.LastResult = result.Summary;
        }, cancellationToken);
        _logger.LogInformation("Picks for {User}: {Summary}", user.Name, result.Summary);
    }

    private static string Pretty(TimeSpan t) =>
        t.TotalHours >= 1 ? $"{(int)t.TotalHours} h {t.Minutes} min" : t.TotalMinutes >= 1 ? $"{(int)t.TotalMinutes} min {t.Seconds} s" : $"{t.Seconds} s";

    public async Task SwitchOffAsync(Guid userId, CancellationToken cancellationToken)
    {
        await _writer.RemoveAllAsync(userId, cancellationToken);
        try { await _tvData.RemoveAsync(userId, cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            _logger.LogWarning("TV app data not removed: {Error}", error.Message);
        }
    }

    private async Task UpdateAsync(Guid userId, Action<UserProfile> change, CancellationToken cancellationToken)
    {
        await using var db = _database.Open();
        var user = await db.Users.FindAsync(new object[] { userId }, cancellationToken);
        if (user is null) return;
        change(user);
        await db.SaveChangesAsync(cancellationToken);
    }
}
