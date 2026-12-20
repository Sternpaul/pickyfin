using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Pickyfin.Server.Data;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Jellyfin;
using Pickyfin.Server.Library;

namespace Pickyfin.Server.Curation;

/// <summary>
/// What the Pickyfin TV app reads, written into Jellyfin: each switched-on user gets one private
/// display-preferences entry (id and client "pickyfin") with every title's related titles and
/// its scores. The TV only ever talks to Jellyfin, so this reaches TVs outside the home network
/// too, like the playlists do; Pickyfin Server itself stays home-only.
///
/// Related titles are worked out for the whole library at once (tags and meaning, as on the admin
/// page) when the library, the tags or the vectors changed (at most every 3 hours: tagging
/// changes something every round), and at least once a day. Each
/// user's copy leaves out what their description rules out; it's written only when it changed.
///
/// The entry's keys, all strings (format version "v" = 1):
/// - ids: every title's Jellyfin id, 32 hex digits each, one after another; a title's place in
///   this list is its number below
/// - related: per title, in the order of ids, its related titles' numbers, best first, comma-
///   separated; titles separated by ";" (empty for titles without any)
/// - lb: per title, its Letterboxd rating × 10 (5–50) or empty; comma-separated
/// - rt: per title, its Rotten Tomatoes score (0–100) or empty; comma-separated
/// - hours: how often the TV should read the entry again
/// - at: when it was written (UTC)
/// - shelves.movie, shelves.series: the shelves for the library pages, as JSON (Shelves.ToJson):
///   "ids" (32 hex digits each, like ids above), "shelves" (k key, t title, f family, w weight,
///   i titles by number, o "d"/"n" day or night, u 1 = keep watched ones, p progress, a a
///   list's whole order for "See all"), lists (every list in the library for the Lists page:
///   k, t, s section, p "seen/count", a its order), and
///   "pinned", "constant", "personal" (shelf keys). Missing when shelves are off.
/// - lists: names of Letterboxd lists, one a line; onlists: per title (in the order of ids) the
///   lists it's on, "list.place" (place 0: not a ranked list), comma-separated, ";" between titles
/// </summary>
public sealed class TvData
{
    public const string PrefsId = "pickyfin", PrefsClient = "pickyfin";
    public const int FormatVersion = 1;
    public const string Key = "tvdata", Title = "Data for the TV app";
    /// <summary>Related titles per title on the TV.</summary>
    public const int RelatedPerTitle = 24;
    /// <summary>Kept per title before a person's description rules some out.</summary>
    private const int Kept = 48;
    private static readonly TimeSpan MaxAge = TimeSpan.FromHours(24), MinAge = TimeSpan.FromHours(3);
    private static readonly string[] Keys = { "v", "at", "hours", "ids", "related", "lb", "rt", "shelves.movie", "shelves.series", "lists", "onlists" };

    private readonly Database _database;
    private readonly Meaning _meaning;
    private readonly JellyfinClient _jellyfin;
    private readonly ILogger<TvData> _logger;
    private readonly ShelfBuilder _shelves;
    private readonly Charts _charts;
    private Library? _library;
    private (string Key, string Names, string On)? _onLists;
    /// <summary>What was last written for each user (a hash), so an unchanged copy isn't written again.</summary>
    private readonly Dictionary<Guid, string> _written = new();

    public TvData(Database database, Meaning meaning, JellyfinClient jellyfin, ShelfBuilder shelves, Charts charts, ILogger<TvData> logger)
    {
        _shelves = shelves;
        _charts = charts;
        _database = database;
        _meaning = meaning;
        _jellyfin = jellyfin;
        _logger = logger;
    }

    /// <summary>The whole library's related titles at one moment.</summary>
    public sealed record Library(string Fingerprint, DateTime Built, List<MovieMetadata> Titles, int[][] Related);

    /// <summary>Brings every switched-on user's entry up to date; switched-off users' entries are removed.</summary>
    public async Task RunAsync(IReadOnlyList<UserProfile> users, CancellationToken cancellationToken)
    {
        var library = await LibraryAsync(cancellationToken);
        var written = 0;
        foreach (var user in users)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!user.Enabled)
                {
                    if (_written.ContainsKey(user.UserId)) await RemoveAsync(user.UserId, cancellationToken);
                    continue;
                }
                var values = Entry(library, BriefProfile.FromJson(user.BriefProfile)?.Effective());
                await AddShelvesAsync(values, user, library, cancellationToken);
                var hash = Hash(values);
                if (_written.TryGetValue(user.UserId, out var last) && last == hash) continue;
                values["at"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                await _jellyfin.SetDisplayPreferencesAsync(user.UserId, PrefsId, PrefsClient, values, cancellationToken);
                _written[user.UserId] = hash;
                written++;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                _logger.LogWarning("TV app data for {User} not written: {Error}", user.Name, error.Message);
            }
        }
        if (written > 0)
            _logger.LogInformation("TV app data written for {Count} user(s): {Titles} titles", written, library.Titles.Count);
    }

    /// <summary>The person's shelves and the lists each title is on; nothing (keys removed) when shelves are off.</summary>
    private async Task AddShelvesAsync(Dictionary<string, string?> values, UserProfile user, Library library, CancellationToken cancellationToken)
    {
        var s = ServerSettings.Current;
        if (!s.ShelvesOn)
        {
            values["shelves.movie"] = values["shelves.series"] = values["lists"] = values["onlists"] = null;
            return;
        }
        try
        {
            var shelves = await _shelves.ForUserAsync(user, cancellationToken);
            values["shelves.movie"] = Shelves.ToJson(shelves.Movies, shelves.Libraries);
            values["shelves.series"] = Shelves.ToJson(shelves.Series, shelves.Libraries);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // The rest is still worth writing; the TV keeps the shelves it had
            _logger.LogWarning("Shelves for {User} not built: {Error}", user.Name, error.Message);
            values.Remove("shelves.movie");
            values.Remove("shelves.series");
        }
        var key = $"{library.Fingerprint}|{library.Built.Ticks}|{_charts.Version}|{string.Join(",", s.ListsOff)}|{string.Join(",", s.ListsOn)}|{string.Join(",", s.ListSectionsOff)}";
        if (_onLists is not { } known || known.Key != key)
        {
            var (names, on) = Shelves.OnLists(library.Titles, _charts.Current, s);
            _onLists = known = (key, names, on);
        }
        values["lists"] = known.Names;
        values["onlists"] = known.On;
    }

    /// <summary>Takes our keys out of the user's entry (switched off).</summary>
    public async Task RemoveAsync(Guid userId, CancellationToken cancellationToken)
    {
        await _jellyfin.SetDisplayPreferencesAsync(userId, PrefsId, PrefsClient, Keys.ToDictionary(k => k, _ => (string?)null), cancellationToken);
        _written.Remove(userId);
    }

    /// <summary>The related titles, worked out again only when something they depend on changed.</summary>
    public async Task<Library> LibraryAsync(CancellationToken cancellationToken)
    {
        var s = ServerSettings.Current;
        List<MovieMetadata> all;
        await using (var db = _database.Open())
            all = await db.Movies.AsNoTracking().Where(m => m.GoneSince == null).ToListAsync(cancellationToken);
        var snapshot = await _meaning.SnapshotAsync(cancellationToken);
        var weight = snapshot.Any ? Math.Clamp(s.MeaningWeight, 0, 100) / 100.0 : 0;

        var fingerprint = string.Join("|",
            FormatVersion, all.Count, all.Count == 0 ? 0 : all.Max(m => m.LastUpdated).Ticks,
            all.Sum(m => (long)(m.LbRating is { } lb ? lb * 10 : 0) + (m.RtScore ?? 0)),
            snapshot.Version, weight, string.Join(",", s.ExcludedLibraries.OrderBy(l => l)));
        // Tagging changes something every few minutes while it runs: at most every few hours then
        if (_library is { } known && DateTime.UtcNow - known.Built < MaxAge
            && (known.Fingerprint == fingerprint || DateTime.UtcNow - known.Built < MinAge))
            return known;

        Jobs.Running(Key, Title, "Working out related titles");
        var started = DateTime.UtcNow;
        // Related titles for described titles in libraries that count; scores for every title that has them
        var related = all.Where(m => m.IsClassified && !s.IsLibraryExcluded(m.Libraries)).ToList();
        var inRelated = related.Select(m => m.ItemId).ToHashSet();
        var titles = related.Concat(all.Where(m => !inRelated.Contains(m.ItemId) && (m.LbRating != null || m.RtScore != null))).ToList();
        var lists = await Task.Run(() => Compute(titles, related.Count, snapshot, weight, Kept), cancellationToken);
        _library = new Library(fingerprint, DateTime.UtcNow, titles, lists);
        _written.Clear(); // everyone's copy is checked again
        _logger.LogInformation("Related titles for the TV app: {Count} titles in {Seconds:0.0} s", related.Count, (DateTime.UtcNow - started).TotalSeconds);
        Jobs.Idle(Key, Title, $"{related.Count} titles", DateTime.UtcNow + MinAge);
        return _library;
    }

    /// <summary>
    /// The related titles of the first <paramref name="count"/> titles (the others only have scores),
    /// best first: the same score as the admin page's related titles (tags and meaning blended),
    /// same kind only (films for a film, series for a series), and the other parts of a film
    /// series first, in the order they came out.
    /// </summary>
    public static int[][] Compute(List<MovieMetadata> titles, int count, Meaning.Snapshot snapshot, double weight, int keep)
    {
        var engine = new SimilarityEngine
        {
            KeywordWeight = SimilarityEngine.StandardKeywordWeight,
            CrewCache = new(),
        };
        // Tag sets are read lazily; read them all now, before several threads compare titles
        foreach (var t in titles.Take(count))
            _ = (t.SubcategorySet, t.MoodSet, t.ThemeSet, t.KeywordSet, t.SeriesKindSet, t.RecSet);

        var result = new int[titles.Count][];
        for (var i = count; i < titles.Count; i++) result[i] = Array.Empty<int>();
        // Batches of one kind: the meaning scores of a whole batch are worked out together
        var batches = Enumerable.Range(0, count).GroupBy(i => titles[i].Kind)
            .SelectMany(kind => kind.Chunk(Batch)).ToList();
        Parallel.ForEach(batches, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, batch =>
        {
            var nearAll = weight > 0 ? snapshot.ScoresFrom(batch.Select(i => titles[i].ItemId).ToList(), titles[batch[0]].IsSeries) : null;
            for (var k = 0; k < batch.Length; k++) Related(batch[k], nearAll?[k]);
        });
        return result;

        void Related(int i, Dictionary<Guid, double>? near)
        {
            var source = titles[i];
            var siblings = new List<int>();
            var scored = new List<(int Index, double Score)>(count);
            for (var j = 0; j < count; j++)
            {
                if (j == i) continue;
                var target = titles[j];
                if (target.Kind != source.Kind) continue;
                if (source.CollectionId is { } collection && target.CollectionId == collection)
                {
                    siblings.Add(j);
                    continue;
                }
                double? meaning = near is not null && near.TryGetValue(target.ItemId, out var v) ? v : null;
                scored.Add((j, Meaning.Blend(engine.CalculateSimilarity(source, target), meaning, weight)));
            }
            result[i] = siblings
                .OrderBy(j => titles[j].ReleaseYear ?? int.MaxValue).ThenBy(j => titles[j].Title, StringComparer.OrdinalIgnoreCase)
                .Concat(scored.OrderByDescending(x => x.Score).ThenBy(x => x.Index).Take(keep).Select(x => x.Index))
                .ToArray();
        }
    }

    /// <summary>Titles compared with the library together (Meaning.Part.Ranks for a batch).</summary>
    private const int Batch = 48;

    /// <summary>One user's entry (without "at"). A title their description rules out is left out of
    /// other titles' lists, unless the title they're looking at is one of those itself.</summary>
    public static Dictionary<string, string?> Entry(Library library, BriefProfile? brief)
    {
        var titles = library.Titles;
        var avoided = brief is null ? null : titles.Select(t => t.IsClassified && Curator.IsAvoided(t, brief)).ToArray();

        var ids = new StringBuilder(titles.Count * 32);
        foreach (var t in titles) ids.Append(t.ItemId.ToString("N"));

        var related = new StringBuilder();
        for (var i = 0; i < titles.Count; i++)
        {
            if (i > 0) related.Append(';');
            var list = library.Related[i];
            var filter = avoided is not null && !avoided[i];
            var first = true;
            var taken = 0;
            foreach (var j in list)
            {
                if (taken == RelatedPerTitle) break;
                if (filter && avoided![j]) continue;
                if (!first) related.Append(',');
                related.Append(j.ToString(CultureInfo.InvariantCulture));
                first = false;
                taken++;
            }
        }

        static string Number(double? v) => v is { } x ? Math.Round(x).ToString(CultureInfo.InvariantCulture) : "";
        return new Dictionary<string, string?>
        {
            ["v"] = FormatVersion.ToString(CultureInfo.InvariantCulture),
            ["hours"] = Math.Clamp(ServerSettings.Current.LetterboxdHours, 1, 168).ToString(CultureInfo.InvariantCulture),
            ["ids"] = ids.ToString(),
            ["related"] = related.ToString(),
            ["lb"] = string.Join(",", titles.Select(t => Number(t.LbRating * 10))),
            ["rt"] = string.Join(",", titles.Select(t => Number(t.RtScore))),
        };
    }

    private static string Hash(Dictionary<string, string?> values) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", values.OrderBy(v => v.Key).Select(v => v.Key + "=" + v.Value)))));
}
