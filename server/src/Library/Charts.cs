using System.Text.Json;
using System.Text.RegularExpressions;
using Pickyfin.Server.Data.Models;

namespace Pickyfin.Server.Library;

/// <summary>
/// Lists and charts from outside, read once a day and kept on disk:
/// - Letterboxd lists from the letterboxd-lists service (ServerSettings.ListsUrl): its film index
///   (public/film-index/) has every film once with each list it's on and its place there, so a
///   few files are read instead of hundreds of lists; names, sections, ranked and films or
///   series come from its lists.json (lists_directory.md on older ones)
/// - Letterboxd's popular films this week (public/popular-this-week.json), in Letterboxd's order
/// - TMDB's trending series this week, for the Shows pages (needs the TMDB key)
/// Everything is matched to the library by TMDB id, then IMDb id.
/// </summary>
public sealed partial class Charts
{
    public const string Key = "charts", Title = "Letterboxd lists and charts";
    private static readonly TimeSpan Every = TimeSpan.FromHours(20), RetryAfter = TimeSpan.FromHours(1);

    /// <summary>A list: its file at the lists service, name and section as the service shows them.</summary>
    public sealed record ListInfo(string File, string Name, string Section, int Total, bool Ranked, bool Series);
    /// <summary>A film on a list, at this place (1 = first).</summary>
    public sealed record Member(int? Tmdb, string? Imdb, int Position);

    public sealed class Data
    {
        public DateTime? Fetched { get; set; }
        public DateTime? TrendingFetched { get; set; }
        public List<ListInfo> Lists { get; set; } = new();
        /// <summary>List file → its films, in the list's order.</summary>
        public Dictionary<string, List<Member>> Members { get; set; } = new();
        public List<Member> Popular { get; set; } = new();
        /// <summary>TMDB TV ids, most trending first.</summary>
        public List<int> TrendingTv { get; set; } = new();
        public string? Error { get; set; }
    }

    private readonly IHttpClientFactory _http;
    private readonly ILogger<Charts> _logger;
    private readonly string _file;
    private DateTime _retryAt = DateTime.MinValue;
    private long _version;

    public Charts(IHttpClientFactory http, DataDirectory dataDirectory, ILogger<Charts> logger)
    {
        _http = http;
        _logger = logger;
        _file = Path.Combine(dataDirectory.Path, "charts.json");
        try
        {
            if (File.Exists(_file)) Current = JsonSerializer.Deserialize<Data>(File.ReadAllText(_file)) ?? new();
        }
        catch (Exception error)
        {
            _logger.LogWarning("Saved lists unreadable, reading them again: {Error}", error.Message);
        }
    }

    public Data Current { get; private set; } = new();
    /// <summary>Changes whenever new data arrived.</summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>Reads what's due: lists and the popular list once a day, trending series once a day.</summary>
    public async Task RunAsync(CancellationToken cancellationToken, bool force = false)
    {
        var s = ServerSettings.Current;
        if (!s.ShelvesOn) { Jobs.Idle(Key, Title, "Off"); return; }
        var now = DateTime.UtcNow;
        if (!force && now < _retryAt) return;
        var listsDue = force || Current.Fetched is not { } f || now - f > Every;
        var trendingDue = !string.IsNullOrWhiteSpace(s.TmdbApiKey) && (force || Current.TrendingFetched is not { } t || now - t > Every);
        if (!listsDue && !trendingDue) return;

        Jobs.Running(Key, Title, "Reading lists");
        var next = Clone(Current);
        var errors = new List<string>();
        var client = _http.CreateClient();
        client.Timeout = TimeSpan.FromSeconds(60);
        if (listsDue)
        {
            try
            {
                await ReadListsAsync(client, s.ListsUrl.TrimEnd('/'), next, cancellationToken);
                next.Fetched = now;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                errors.Add("Lists: " + error.Message);
            }
        }
        if (trendingDue)
        {
            try
            {
                next.TrendingTv = await TrendingTvAsync(client, s.TmdbApiKey!.Trim(), cancellationToken);
                next.TrendingFetched = now;
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                errors.Add("TMDB trending: " + error.Message);
            }
        }
        next.Error = errors.Count > 0 ? string.Join("; ", errors) : null;
        Current = next;
        Interlocked.Increment(ref _version);
        try { await File.WriteAllTextAsync(_file, JsonSerializer.Serialize(next), cancellationToken); }
        catch (Exception error) when (error is not OperationCanceledException) { _logger.LogWarning("Lists not kept on disk: {Error}", error.Message); }

        if (errors.Count > 0)
        {
            _retryAt = now + RetryAfter;
            _logger.LogWarning("Lists and charts: {Error}", next.Error);
            Jobs.Idle(Key, Title, "Failed: " + Jobs.Short(next.Error!), _retryAt, error: true);
        }
        else
        {
            _logger.LogInformation("Lists and charts read: {Lists} lists, {Popular} popular films, {Trending} trending series", next.Lists.Count, next.Popular.Count, next.TrendingTv.Count);
            Jobs.Idle(Key, Title, $"{next.Lists.Count} lists, {next.Popular.Count} popular", now + Every);
        }
    }

    private static async Task ReadListsAsync(HttpClient client, string baseUrl, Data into, CancellationToken cancellationToken)
    {
        // The film index: every film once, with its lists and places
        using var index = JsonDocument.Parse(await client.GetStringAsync($"{baseUrl}/public/film-index/_index.json", cancellationToken));
        var members = new Dictionary<string, List<Member>>(StringComparer.OrdinalIgnoreCase);
        foreach (var shard in index.RootElement.GetProperty("shards").EnumerateObject())
        {
            var file = shard.Value.GetProperty("file").GetString();
            if (string.IsNullOrEmpty(file)) continue;
            using var doc = JsonDocument.Parse(await client.GetStringAsync($"{baseUrl}/public/film-index/{file}", cancellationToken));
            foreach (var film in doc.RootElement.GetProperty("films").EnumerateObject())
            {
                var (tmdb, imdb) = Ids(film.Value);
                if (tmdb is null && imdb is null) continue;
                if (!film.Value.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array) continue;
                foreach (var on in lists.EnumerateArray())
                {
                    var list = on.TryGetProperty("list", out var l) ? l.GetString() : null;
                    if (string.IsNullOrEmpty(list)) continue;
                    var position = on.TryGetProperty("position", out var p) && p.TryGetInt32(out var pi) ? pi : int.MaxValue;
                    (members.TryGetValue(list, out var m) ? m : members[list] = new()).Add(new Member(tmdb, imdb, position));
                }
            }
        }
        foreach (var m in members.Values) m.Sort((a, b) => a.Position.CompareTo(b.Position));

        // Names, sections, whether ranked, films or series: lists.json, the service's index of
        // its lists. Files it doesn't name (cut-down copies for import lists) are left out.
        into.Members = members;
        Dictionary<string, ListInfo>? index2 = null;
        try { index2 = ParseIndex(await client.GetStringAsync($"{baseUrl}/lists.json", cancellationToken)); }
        catch (Exception error) when (error is HttpRequestException or JsonException) { /* the older directory then */ }
        if (index2 is { Count: > 0 })
        {
            into.Lists = index2.Values.Where(l => members.ContainsKey(l.File)).OrderBy(l => l.Section).ThenBy(l => l.Name).ToList();
        }
        else
        {
            var named = new Dictionary<string, (string Name, string Section, int Total)>(StringComparer.OrdinalIgnoreCase);
            try { named = ParseDirectory(await client.GetStringAsync($"{baseUrl}/lists_directory.md", cancellationToken)); }
            catch (HttpRequestException) { /* names from the file names then */ }
            into.Lists = members.Keys.Select(file =>
            {
                var (name, section, total) = named.TryGetValue(file, out var n) ? n : (NameFromFile(file), "Other", members[file].Count);
                return new ListInfo(file, name, section, total, IsRanked(name), IsSeriesList(name));
            }).OrderBy(l => l.Section).ThenBy(l => l.Name).ToList();
        }

        using var popular = JsonDocument.Parse(await client.GetStringAsync($"{baseUrl}/public/popular-this-week.json", cancellationToken));
        into.Popular = popular.RootElement.EnumerateArray()
            .Select((film, i) => { var (tmdb, imdb) = Ids(film); return new Member(tmdb, imdb, i + 1); })
            .Where(m => m.Tmdb is not null || m.Imdb is not null).ToList();
    }

    private static async Task<List<int>> TrendingTvAsync(HttpClient client, string key, CancellationToken cancellationToken)
    {
        var ids = new List<int>();
        for (var page = 1; page <= 3; page++)
        {
            using var doc = JsonDocument.Parse(await client.GetStringAsync($"https://api.themoviedb.org/3/trending/tv/week?api_key={Uri.EscapeDataString(key)}&page={page}", cancellationToken));
            foreach (var show in doc.RootElement.GetProperty("results").EnumerateArray())
                if (show.TryGetProperty("id", out var id) && id.TryGetInt32(out var tv) && !ids.Contains(tv)) ids.Add(tv);
        }
        return ids;
    }

    private static (int? Tmdb, string? Imdb) Ids(JsonElement film)
    {
        int? tmdb = film.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt32(out var t) ? t : null;
        var imdb = film.TryGetProperty("imdb_id", out var im) && im.ValueKind == JsonValueKind.String && im.GetString() is { Length: > 2 } i ? i : null;
        return (tmdb, imdb);
    }

    /// <summary>
    /// lists.json: [{name, section, json, size, ranked, type: "films"/"series"}, …], one per list.
    /// </summary>
    public static Dictionary<string, ListInfo> ParseIndex(string json)
    {
        var result = new Dictionary<string, ListInfo>(StringComparer.OrdinalIgnoreCase);
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;
        foreach (var l in doc.RootElement.EnumerateArray())
        {
            string? Text(string name) => l.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var file = Text("json")?.Split('/').Last();
            if (string.IsNullOrEmpty(file)) continue;
            var name = Text("name") is { Length: > 0 } n ? n : NameFromFile(file);
            var size = l.TryGetProperty("size", out var sz) && sz.TryGetInt32(out var si) ? si : 0;
            var ranked = l.TryGetProperty("ranked", out var r) && r.ValueKind is JsonValueKind.True or JsonValueKind.False ? r.GetBoolean() : IsRanked(name);
            var series = Text("type") is { } type ? type == "series" : IsSeriesList(name);
            result.TryAdd(file, new ListInfo(file, name, Text("section") ?? "Other", size, ranked, series));
        }
        return result;
    }

    /// <summary>
    /// lists_directory.md (older services without lists.json): a table per section, a bold row starting each section, then a row per
    /// list with its name, status and a RAW link to its file.
    /// </summary>
    public static Dictionary<string, (string Name, string Section, int Total)> ParseDirectory(string markdown)
    {
        var result = new Dictionary<string, (string, string, int)>(StringComparer.OrdinalIgnoreCase);
        var section = "Other";
        foreach (var line in markdown.Split('\n'))
        {
            if (SectionRow().Match(line) is { Success: true } s) { section = s.Groups[1].Value.Trim(); continue; }
            if (ListRow().Match(line) is not { Success: true } row) continue;
            var raw = RawLink().Match(line);
            if (!raw.Success) continue;
            var file = raw.Groups[1].Value.Split('/').Last();
            var cells = line.Split('|');
            var total = cells.Length > 4 && int.TryParse(cells[4].Trim(), out var n) ? n : 0;
            result.TryAdd(file, (Clean(row.Groups[1].Value), section, total));
        }
        return result;
    }

    private static string Clean(string name) => name.Replace("\\", "").Trim();

    /// <summary>"top-100-german-films.json" → "Top 100 German Films".</summary>
    public static string NameFromFile(string file) =>
        string.Join(' ', Path.GetFileNameWithoutExtension(file).Split('-', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));

    /// <summary>A list whose order means something (a top list); others, like 1001 Movies or Criterion, are collections.</summary>
    public static bool IsRanked(string name) => RankedWords().IsMatch(name);
    public static bool IsSeriesList(string name) => SeriesWords().IsMatch(name);

    private static Data Clone(Data d) => new()
    {
        Fetched = d.Fetched, TrendingFetched = d.TrendingFetched, Lists = d.Lists, Members = d.Members,
        Popular = d.Popular, TrendingTv = d.TrendingTv, Error = d.Error,
    };

    [GeneratedRegex(@"^\|\s*\*\*(.+?)\*\*\s*\|")] private static partial Regex SectionRow();
    [GeneratedRegex(@"^\|\s*\[(.+?)\]\(")] private static partial Regex ListRow();
    [GeneratedRegex(@"\[RAW\]\(([^)\s]+\.json)\)")] private static partial Regex RawLink();
    [GeneratedRegex(@"\b(top|greatest|highest|best|most)\b", RegexOptions.IgnoreCase)] private static partial Regex RankedWords();
    [GeneratedRegex(@"\b(series|miniseries|tv)\b", RegexOptions.IgnoreCase)] private static partial Regex SeriesWords();

    /// <summary>Finds library titles by TMDB id (films and series apart: their ids are separate ranges), then IMDb id.</summary>
    public sealed class Matcher
    {
        private readonly Dictionary<int, Guid> _movies = new(), _series = new();
        private readonly Dictionary<string, Guid> _imdb = new(StringComparer.OrdinalIgnoreCase);

        public Matcher(IEnumerable<MovieMetadata> titles)
        {
            foreach (var t in titles)
            {
                if (t.TmdbId is { } tmdb) (t.IsSeries ? _series : _movies).TryAdd(tmdb, t.ItemId);
                if (!string.IsNullOrEmpty(t.ImdbId)) _imdb.TryAdd(t.ImdbId, t.ItemId);
            }
        }

        public Guid? Find(Member m, bool series = false) =>
            m.Tmdb is { } tmdb && (series ? _series : _movies).TryGetValue(tmdb, out var id) ? id
            : m.Imdb is { } imdb && _imdb.TryGetValue(imdb, out var byImdb) ? byImdb
            : null;

        public Guid? FindSeries(int tmdb) => _series.TryGetValue(tmdb, out var id) ? id : null;
    }
}
