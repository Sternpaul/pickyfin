using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pickyfin.Server.Data;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Jellyfin;
using Pickyfin.Server.Library;

namespace Pickyfin.Server.Curation;

/// <summary>
/// Gathers what one person's shelves are made from (what they may see and have watched, in
/// Jellyfin and on Letterboxd, their description, the admin's changes) and builds them
/// (Shelves.Build). Kept for a while: built again when something they depend on changed, and
/// at least every two hours (new things watched).
/// </summary>
public sealed class ShelfBuilder
{
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(2);

    private readonly Database _database;
    private readonly MovieStore _store;
    private readonly JellyfinClient _jellyfin;
    private readonly Charts _charts;
    private readonly Dictionary<Guid, (string Fingerprint, DateTime Built, Result Result)> _cache = new();
    private readonly object _lock = new();

    public ShelfBuilder(Database database, MovieStore store, JellyfinClient jellyfin, Charts charts)
    {
        _database = database;
        _store = store;
        _jellyfin = jellyfin;
        _charts = charts;
    }

    /// <summary>Libraries: each title's libraries (MovieMetadata.Libraries), for Shelves.ToJson.</summary>
    public sealed record Result(ShelfSet Movies, ShelfSet Series, DateTime Built, Func<Guid, string?> Libraries);

    /// <summary>Builds them again next time (the admin changed something for this person).</summary>
    public void Forget(Guid userId)
    {
        lock (_lock) _cache.Remove(userId);
    }

    public void ForgetAll()
    {
        lock (_lock) _cache.Clear();
    }

    public async Task<Result> ForUserAsync(UserProfile user, CancellationToken cancellationToken, bool fresh = false)
    {
        var s = ServerSettings.Current;
        var today = Moments.Today();
        var fingerprint = string.Join("|", _charts.Version, today, user.Shelves, user.BriefProfile?.GetHashCode(), user.HiddenItems,
            user.LastSeenPlay, user.LastSeenEpisode, user.UseLetterboxd, user.LetterboxdSynced,
            JsonSerializer.Serialize(new { s.ShelvesOn, s.ShelfFamiliesOff, s.ListSectionsOff, s.ListsOff, s.ListsOn, s.MomentsOff, s.CustomMoments, s.ExcludedLibraries }));
        lock (_lock)
            if (!fresh && _cache.TryGetValue(user.UserId, out var known) && known.Fingerprint == fingerprint && DateTime.UtcNow - known.Built < MaxAge)
                return known.Result;

        var all = (await _store.GetAllTitlesAsync(cancellationToken)).Where(m => !s.IsLibraryExcluded(m.Libraries)).ToDictionary(m => m.ItemId);
        var movies = await _jellyfin.GetMoviesAsync(user.UserId, withDetails: false, cancellationToken);
        var series = await _jellyfin.GetSeriesAsync(user.UserId, withDetails: false, cancellationToken);

        var watched = new HashSet<Guid>();
        foreach (var i in movies)
            if (i.UserData is { Played: true } or { PlaybackPositionTicks: > 0 }) watched.Add(i.Id);
        foreach (var i in series)
            if (i.UserData is { Played: true } or { PlayedPercentage: > 0 }) watched.Add(i.Id);
        if (user.UseLetterboxd)
        {
            await using var db = _database.Open();
            foreach (var id in await db.Letterboxd.AsNoTracking().Where(f => f.UserId == user.UserId && f.Kind == "watched" && f.ItemId != null)
                         .Select(f => f.ItemId!.Value).ToListAsync(cancellationToken))
                watched.Add(id);
        }
        // Where they're from, as far as Jellyfin knows: only a nudge, so never worth failing over
        string? language = null, country = null;
        try
        {
            language = Origins.LanguageOfCode((await _jellyfin.GetUsersAsync(cancellationToken)).FirstOrDefault(u => u.Id == user.UserId)?.AudioLanguage);
            country = Origins.CountryOfCode(await _jellyfin.GetCountryCodeAsync(cancellationToken));
        }
        catch (Exception error) when (error is JellyfinException or HttpRequestException or JsonException) { }
        var ignored = user.IgnoredIds();
        var history = movies.Where(i => i.UserData is { Played: true } && !ignored.Contains(i.Id))
            .Where(i => user.CountHistoryFrom is null || (i.UserData!.LastPlayedDate ?? DateTime.MinValue) >= user.CountHistoryFrom)
            .OrderByDescending(i => i.UserData!.LastPlayedDate ?? DateTime.MinValue)
            .Select(i => all.GetValueOrDefault(i.Id)).Where(m => m is not null).Select(m => m!).ToList();

        var brief = BriefProfile.FromJson(user.BriefProfile)?.Effective();
        var edits = UserShelves.Parse(user.Shelves);
        var takenOut = user.HiddenIds();
        var charts = _charts.Current;
        ShelfSet Build(string kind, IEnumerable<JellyfinItem> visible) => Shelves.Build(new ShelfInput(
            kind, visible.Select(i => all.GetValueOrDefault(i.Id)).Where(m => m is not null).Select(m => m!).ToList(),
            watched, brief, history, takenOut, charts, edits, today, user.UserId) { Language = language, Country = country }, s);

        var result = await Task.Run(() => new Result(Build(MovieMetadata.MovieKind, movies), Build(MovieMetadata.SeriesKind, series), DateTime.UtcNow,
            id => all.TryGetValue(id, out var m) ? m.Libraries : null), cancellationToken);
        lock (_lock) _cache[user.UserId] = (fingerprint, DateTime.UtcNow, result);
        return result;
    }
}
