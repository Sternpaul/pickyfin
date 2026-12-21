using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pickyfin.Server.Jellyfin;

public sealed record JellyfinUser(Guid Id, string Name, bool IsAdministrator, bool IsDisabled)
{
    /// <summary>The audio language they set in Jellyfin ("ger"); null = none.</summary>
    public string? AudioLanguage { get; init; }
}

/// <summary>A movie as Jellyfin returns it, with only the fields this service reads.</summary>
public sealed class JellyfinItem
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public int? ProductionYear { get; set; }
    public string? Overview { get; set; }
    public float? CommunityRating { get; set; }
    public float? CriticRating { get; set; }
    public long? RunTimeTicks { get; set; }
    public DateTime? DateCreated { get; set; }
    public List<string>? Genres { get; set; }
    public string? OriginalTitle { get; set; }
    public List<string>? ProductionLocations { get; set; }
    public Dictionary<string, string>? ProviderIds { get; set; }
    public List<JellyfinPerson>? People { get; set; }
    public JellyfinUserData? UserData { get; set; }

    // Series only
    /// <summary>"Continuing" or "Ended".</summary>
    public string? Status { get; set; }
    public DateTime? EndDate { get; set; }
    public List<JellyfinNamed>? Studios { get; set; }
    /// <summary>For a series: its seasons (a "Specials" season counts too).</summary>
    public int? ChildCount { get; set; }
    /// <summary>For a series: its episodes.</summary>
    public int? RecursiveItemCount { get; set; }

    // Episodes only
    public Guid? SeriesId { get; set; }
    /// <summary>For an episode: its season number (0 = specials).</summary>
    public int? ParentIndexNumber { get; set; }
}

public sealed class JellyfinNamed
{
    public string Name { get; set; } = "";
}

public sealed class JellyfinPerson
{
    public string Name { get; set; } = "";
    public string? Type { get; set; }
}

public sealed class JellyfinUserData
{
    public bool Played { get; set; }
    public int PlayCount { get; set; }
    public bool IsFavorite { get; set; }
    public DateTime? LastPlayedDate { get; set; }
    public long PlaybackPositionTicks { get; set; }
    /// <summary>For a series: how much of it was played, 0–100.</summary>
    public double? PlayedPercentage { get; set; }
}

public sealed class JellyfinException(string message) : Exception(message);

/// <summary>
/// Talks to Jellyfin's web API with an API key. An API key acts as an administrator,
/// so it can read every user's library and history and create playlists for them.
/// </summary>
public sealed class JellyfinClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new FlexibleGuidConverter() },
    };

    private const string MovieFields = "Overview,ProviderIds,People,Genres,DateCreated,CriticRating,CommunityRating,ProductionYear,OriginalTitle,ProductionLocations";
    // Status and EndDate come with every series; seasons, episodes and the network need asking for
    private const string SeriesFields = MovieFields + ",Studios,ChildCount,RecursiveItemCount";

    private readonly HttpClient _http;

    public JellyfinClient(HttpClient http) => _http = http;

    private static ServerSettings Settings => ServerSettings.Current;

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Settings.JellyfinUrl) && !string.IsNullOrWhiteSpace(Settings.JellyfinApiKey);

    private HttpRequestMessage Request(HttpMethod method, string path, string? token = null)
    {
        if (string.IsNullOrWhiteSpace(Settings.JellyfinUrl)) throw new JellyfinException("Jellyfin address is not set.");
        var request = new HttpRequestMessage(method, Settings.JellyfinUrl + path);
        var auth = "MediaBrowser Client=\"Pickyfin Server\", Device=\"Pickyfin Server\", DeviceId=\"pickyfin-server\", Version=\"1.0\"";
        var key = token ?? Settings.JellyfinApiKey;
        if (!string.IsNullOrWhiteSpace(key)) auth += $", Token=\"{key}\"";
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        return request;
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new JellyfinException($"Jellyfin {request.Method} {request.RequestUri?.AbsolutePath} failed: {(int)response.StatusCode} {response.ReasonPhrase}");
        return (await response.Content.ReadFromJsonAsync<T>(Json, cancellationToken))!;
    }

    private async Task SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new JellyfinException($"Jellyfin {request.Method} {request.RequestUri?.AbsolutePath} failed: {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    private sealed class ItemsPage
    {
        public List<JellyfinItem> Items { get; set; } = new();
        public int TotalRecordCount { get; set; }
    }

    private sealed class UserDto
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public PolicyDto? Policy { get; set; }
        public ConfigurationDto? Configuration { get; set; }
    }

    private sealed class ConfigurationDto
    {
        public string? AudioLanguagePreference { get; set; }
    }

    private sealed class PolicyDto
    {
        public bool IsAdministrator { get; set; }
        public bool IsDisabled { get; set; }
    }

    public async Task<(string Name, string Version)> GetServerInfoAsync(CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync<JsonDocument>(Request(HttpMethod.Get, "/System/Info"), cancellationToken);
        var root = document.RootElement;
        return (root.GetProperty("ServerName").GetString() ?? "Jellyfin", root.TryGetProperty("Version", out var v) ? v.GetString() ?? "?" : "?");
    }

    public async Task<List<JellyfinUser>> GetUsersAsync(CancellationToken cancellationToken = default)
    {
        var users = await SendAsync<List<UserDto>>(Request(HttpMethod.Get, "/Users"), cancellationToken);
        return users.Select(u => new JellyfinUser(u.Id, u.Name, u.Policy?.IsAdministrator ?? false, u.Policy?.IsDisabled ?? false)
            { AudioLanguage = u.Configuration?.AudioLanguagePreference }).ToList();
    }

    /// <summary>The country Jellyfin fetches metadata for ("DE"): where the server's people most likely are.</summary>
    public async Task<string?> GetCountryCodeAsync(CancellationToken cancellationToken = default)
    {
        using var document = await SendAsync<JsonDocument>(Request(HttpMethod.Get, "/System/Configuration"), cancellationToken);
        return document.RootElement.TryGetProperty("MetadataCountryCode", out var c) ? c.GetString() : null;
    }

    /// <summary>All movies the given user may see, with their watch state.</summary>
    public Task<List<JellyfinItem>> GetMoviesAsync(Guid userId, bool withDetails, CancellationToken cancellationToken = default) =>
        GetAllPagesAsync($"/Items?userId={userId}&Recursive=true&IncludeItemTypes=Movie&Fields={(withDetails ? MovieFields : "ProductionYear")}&EnableImages=false&EnableUserData=true", 500, cancellationToken);

    /// <summary>All series the given user may see.</summary>
    public Task<List<JellyfinItem>> GetSeriesAsync(Guid userId, bool withDetails, CancellationToken cancellationToken = default) =>
        GetAllPagesAsync($"/Items?userId={userId}&Recursive=true&IncludeItemTypes=Series&Fields={(withDetails ? SeriesFields : "ProductionYear")}&EnableImages=false&EnableUserData=true", 500, cancellationToken);

    /// <summary>Every episode the user finished, with its series and when they last played it.</summary>
    public Task<List<JellyfinItem>> GetWatchedEpisodesAsync(Guid userId, CancellationToken cancellationToken = default) =>
        GetAllPagesAsync($"/Items?userId={userId}&Recursive=true&IncludeItemTypes=Episode&IsPlayed=true&EnableImages=false&EnableUserData=true", 2000, cancellationToken);

    private async Task<List<JellyfinItem>> GetAllPagesAsync(string query, int pageSize, CancellationToken cancellationToken)
    {
        var all = new List<JellyfinItem>();
        for (var start = 0; ; start += pageSize)
        {
            var page = await SendAsync<ItemsPage>(Request(HttpMethod.Get, $"{query}&StartIndex={start}&Limit={pageSize}"), cancellationToken);
            all.AddRange(page.Items);
            if (page.Items.Count < pageSize) break;
        }
        return all;
    }

    /// <summary>When the user last finished a movie (or an episode: type "Episode"), or null if never. A cheap way to notice new watches.</summary>
    public async Task<DateTime?> GetLastPlayedAsync(Guid userId, CancellationToken cancellationToken = default, string type = "Movie")
    {
        var page = await SendAsync<ItemsPage>(Request(HttpMethod.Get,
            $"/Items?userId={userId}&Recursive=true&IncludeItemTypes={type}&IsPlayed=true&SortBy=DatePlayed&SortOrder=Descending&Limit=1&EnableImages=false&EnableUserData=true"),
            cancellationToken);
        return page.Items.FirstOrDefault()?.UserData?.LastPlayedDate;
    }

    public sealed record Library(Guid Id, string Name, string? CollectionType)
    {
        /// <summary>Movie libraries and mixed ones (no type) can hold movies.</summary>
        public bool HoldsMovies => CollectionType is null or "" or "movies" or "mixed" or "homevideos";
        /// <summary>TV libraries and mixed ones can hold series.</summary>
        public bool HoldsSeries => CollectionType is null or "" or "tvshows" or "mixed";
    }

    private sealed class VirtualFolder
    {
        public string Name { get; set; } = "";
        public string? CollectionType { get; set; }
        public Guid ItemId { get; set; }
    }

    /// <summary>Libraries that can hold movies or series (movie, TV and mixed libraries).</summary>
    public async Task<List<Library>> GetLibrariesAsync(CancellationToken cancellationToken = default)
    {
        var folders = await SendAsync<List<VirtualFolder>>(Request(HttpMethod.Get, "/Library/VirtualFolders"), cancellationToken);
        return folders
            .Select(f => new Library(f.ItemId, f.Name, f.CollectionType))
            .Where(l => l.HoldsMovies || l.HoldsSeries)
            .ToList();
    }

    /// <summary>Ids of all movies (or series: type "Series") in one library.</summary>
    public async Task<List<Guid>> GetLibraryItemIdsAsync(Guid userId, Guid libraryId, string type = "Movie", CancellationToken cancellationToken = default) =>
        (await GetAllPagesAsync($"/Items?userId={userId}&ParentId={libraryId}&Recursive=true&IncludeItemTypes={type}&EnableImages=false&EnableUserData=false", 2000, cancellationToken))
            .Select(i => i.Id).ToList();


    private sealed class CreatedPlaylist
    {
        public Guid Id { get; set; }
    }

    /// <summary>Creates a private playlist owned by the user.</summary>
    public async Task<Guid> CreatePlaylistAsync(Guid userId, string name, IReadOnlyList<Guid> itemIds, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Post, "/Playlists");
        request.Content = JsonContent.Create(new
        {
            Name = name,
            Ids = itemIds,
            UserId = userId,
            MediaType = "Video",
            IsPublic = false,
        }, options: Json);
        var created = await SendAsync<CreatedPlaylist>(request, cancellationToken);
        return created.Id;
    }

    /// <summary>A movie's poster, for the admin page (which can't reach Jellyfin itself).</summary>
    public async Task<HttpResponseMessage> GetPosterAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Get, $"/Items/{itemId}/Images/Primary?fillHeight=360&quality=85");
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>Deletes an item (here: one of our playlists). A playlist already gone is fine.</summary>
    public async Task DeleteItemAsync(Guid itemId, CancellationToken cancellationToken = default)
    {
        using var response = await _http.SendAsync(Request(HttpMethod.Delete, $"/Items/{itemId}"), cancellationToken);
        if (!response.IsSuccessStatusCode && response.StatusCode != System.Net.HttpStatusCode.NotFound)
            throw new JellyfinException($"Jellyfin could not delete playlist {itemId}: {(int)response.StatusCode} {response.ReasonPhrase}");
    }

    /// <summary>Marks a title as watched by the user in Jellyfin, on the given day (e.g. seen elsewhere).</summary>
    public Task MarkPlayedAsync(Guid userId, Guid itemId, DateTime date, CancellationToken cancellationToken = default) =>
        SendAsync(Request(HttpMethod.Post, $"/UserPlayedItems/{itemId}?userId={userId}&datePlayed={Uri.EscapeDataString(date.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", System.Globalization.CultureInfo.InvariantCulture))}"), cancellationToken);

    /// <summary>Marks a title as not watched by the user in Jellyfin.</summary>
    public Task MarkUnplayedAsync(Guid userId, Guid itemId, CancellationToken cancellationToken = default) =>
        SendAsync(Request(HttpMethod.Delete, $"/UserPlayedItems/{itemId}?userId={userId}"), cancellationToken);

    /// <summary>
    /// Sets some of a user's display preferences (Jellyfin's per-user store of client settings):
    /// the entry is read first and written back whole, with only these keys changed (null removes
    /// one). Jellyfin fills a few fields of its own into every entry (skip lengths and others) and
    /// resets them when a write leaves them out, so a blind write would change them. Only the user
    /// themself and an administrator can read or write an entry.
    /// </summary>
    public async Task SetDisplayPreferencesAsync(Guid userId, string id, string client, IReadOnlyDictionary<string, string?> values, CancellationToken cancellationToken = default)
    {
        var path = $"/DisplayPreferences/{Uri.EscapeDataString(id)}?userId={userId:N}&client={Uri.EscapeDataString(client)}";
        var entry = await SendAsync<System.Text.Json.Nodes.JsonObject>(Request(HttpMethod.Get, path), cancellationToken);
        if (entry["CustomPrefs"] is not System.Text.Json.Nodes.JsonObject prefs)
            entry["CustomPrefs"] = prefs = new System.Text.Json.Nodes.JsonObject();
        foreach (var (key, value) in values)
        {
            if (value is null) prefs.Remove(key);
            else prefs[key] = value;
        }
        entry["Id"] = id;
        entry["Client"] = client;
        var request = Request(HttpMethod.Post, path);
        request.Content = new StringContent(entry.ToJsonString(), System.Text.Encoding.UTF8, "application/json");
        await SendAsync(request, cancellationToken);
    }

    /// <summary>Names and ids of the playlists the user can see.</summary>
    public async Task<List<JellyfinItem>> GetPlaylistsAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var page = await SendAsync<ItemsPage>(Request(HttpMethod.Get,
            $"/Items?userId={userId}&Recursive=true&IncludeItemTypes=Playlist&EnableImages=false"), cancellationToken);
        return page.Items;
    }

    // ---- admin login for the settings page ----

    private sealed class AuthResult
    {
        public UserDto? User { get; set; }
        public string? AccessToken { get; set; }
    }

    /// <summary>Whether a Jellyfin user's access token is valid (the TV app signs in with one).</summary>
    public async Task<bool> IsValidTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        using var response = await _http.SendAsync(Request(HttpMethod.Get, "/Users/Me", token), cancellationToken);
        return response.IsSuccessStatusCode;
    }

    /// <summary>Checks a Jellyfin username and password; returns the user if they're an administrator.</summary>
    public async Task<JellyfinUser?> AuthenticateAdminAsync(string username, string password, CancellationToken cancellationToken = default)
    {
        var request = Request(HttpMethod.Post, "/Users/AuthenticateByName", token: "");
        request.Content = JsonContent.Create(new { Username = username, Pw = password }, options: Json);
        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        var result = await response.Content.ReadFromJsonAsync<AuthResult>(Json, cancellationToken);
        if (result?.User is not { } user || user.Policy?.IsAdministrator != true) return null;

        // Log the session we just opened out again; the page keeps its own cookie
        if (!string.IsNullOrEmpty(result.AccessToken))
        {
            try { await SendAsync(Request(HttpMethod.Post, "/Sessions/Logout", result.AccessToken), cancellationToken); }
            catch (JellyfinException) { }
        }
        return new JellyfinUser(user.Id, user.Name, true, false);
    }
}
