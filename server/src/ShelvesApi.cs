using Microsoft.EntityFrameworkCore;
using Pickyfin.Server.Curation;
using Pickyfin.Server.Data;
using Pickyfin.Server.Data.Models;
using Pickyfin.Server.Library;
using Pickyfin.Server.Worker;

namespace Pickyfin.Server;

/// <summary>Endpoints behind the Shelves page and each person's Shelves tab.</summary>
public static class ShelvesApi
{
    public sealed record ShelfSettings(
        bool ShelvesOn, string? ListsUrl, List<string>? ShelfFamiliesOff, List<string>? ListSectionsOff,
        List<string>? ListsOff, List<string>? ListsOn, List<string>? MomentsOff, string? CustomMoments);

    public static void MapShelvesApi(this RouteGroupBuilder admin)
    {
        // Everything shelves can be made of, and what's switched off for everyone
        admin.MapGet("/shelves", async (Charts charts, MovieStore store, CancellationToken ct) =>
        {
            var s = ServerSettings.Current;
            var data = charts.Current;
            var titles = (await store.GetAllTitlesAsync(ct)).Where(m => !s.IsLibraryExcluded(m.Libraries)).ToList();
            var matcher = new Charts.Matcher(titles);
            var today = Moments.Today();
            var active = Moments.Active(today, s).Select(m => m.Key).ToHashSet();
            return Results.Ok(new
            {
                s.ShelvesOn, s.ListsUrl, s.CustomMoments, s.ListsOff, s.ListsOn,
                Fetched = data.Fetched, data.TrendingFetched, data.Error,
                Popular = data.Popular.Count, PopularInLibrary = data.Popular.Count(m => matcher.Find(m) is not null),
                Trending = data.TrendingTv.Count, TrendingInLibrary = data.TrendingTv.Count(t => matcher.FindSeries(t) is not null),
                Families = Shelves.Families.Select(f => new { f.Key, f.Name, f.About, Off = s.ShelfFamiliesOff.Contains(f.Key) }),
                Sections = data.Lists.GroupBy(l => l.Section).Select(g => new { Name = g.Key, Lists = g.Count(), Off = s.ListSectionsOff.Contains(g.Key) }),
                Lists = data.Lists.Select(l =>
                {
                    var inLibrary = data.Members.TryGetValue(l.File, out var m) ? m.Count(x => matcher.Find(x) is not null) : 0;
                    return new
                    {
                        l.File, l.Name, l.Section, l.Total, l.Ranked, InLibrary = inLibrary, On = Shelves.IsListOn(l, s),
                        Often = Shelves.HowOften(Shelves.ListImportance(l, inLibrary)),
                    };
                }),
                Moments = Moments.BuiltIn.Select(m => new { m.Key, m.Name, m.When, Off = s.MomentsOff.Contains(m.Key), Now = m.Key == "seasons" || active.Contains(m.Key) }),
                Today = today.ToString("yyyy-MM-dd"),
            });
        });

        admin.MapPut("/shelves", (ShelfSettings change, ShelfBuilder builder, RefreshService worker) =>
        {
            var settings = ServerSettings.Current.Clone();
            settings.ShelvesOn = change.ShelvesOn;
            if (!string.IsNullOrWhiteSpace(change.ListsUrl)) settings.ListsUrl = change.ListsUrl.Trim().TrimEnd('/');
            if (change.ShelfFamiliesOff is not null) settings.ShelfFamiliesOff = change.ShelfFamiliesOff.Distinct().ToList();
            if (change.ListSectionsOff is not null) settings.ListSectionsOff = change.ListSectionsOff.Distinct().ToList();
            if (change.ListsOff is not null) settings.ListsOff = change.ListsOff.Distinct().ToList();
            if (change.ListsOn is not null) settings.ListsOn = change.ListsOn.Distinct().ToList();
            if (change.MomentsOff is not null) settings.MomentsOff = change.MomentsOff.Distinct().ToList();
            if (change.CustomMoments is not null) settings.CustomMoments = change.CustomMoments;
            ServerSettings.Save(settings);
            builder.ForgetAll();
            worker.Wake();
            return Results.Ok();
        });

        // Read the lists and charts again now
        admin.MapPost("/shelves/fetch", async (Charts charts, ShelfBuilder builder, RefreshService worker, CancellationToken ct) =>
        {
            await charts.RunAsync(ct, force: true);
            builder.ForgetAll();
            worker.Wake();
            return Results.Ok(new { charts.Current.Error, Lists = charts.Current.Lists.Count });
        });

        // One person's shelves as they are now, a visit as the TV could show it, and the admin's changes
        admin.MapGet("/users/{id:guid}/shelves", async (Guid id, Database database, ShelfBuilder builder, MovieStore store, Charts charts, CancellationToken ct) =>
        {
            UserProfile? user;
            await using (var db = database.Open())
                user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.UserId == id, ct);
            if (user is null) return Results.NotFound();
            var result = await builder.ForUserAsync(user, ct, fresh: true);
            var titles = (await store.GetAllTitlesAsync(ct)).ToDictionary(m => m.ItemId);
            var edits = UserShelves.Parse(user.Shelves);
            var hour = TimeZoneHour();

            object Item(Guid i) => titles.TryGetValue(i, out var m) ? new { Id = i, m.Title, Year = m.ReleaseYear } : new { Id = i, Title = "(not in the library)", Year = (int?)null };
            object View(ShelfSet set)
            {
                var visit = Shelves.Visit(set, new Random(), hour);
                return new
                {
                    set.Pinned, set.Constant, set.Personal,
                    Visit = visit.Select(s => s.Key),
                    Shelves = set.Shelves.Select(s => new
                    {
                        s.Key, s.Title, s.Family, s.Weight, s.Note, s.Progress, s.Time, Count = s.Items.Count,
                        Items = s.Items.Take(14).Select(Item),
                    }),
                };
            }
            var lists = charts.Current.Lists;
            return Results.Ok(new
            {
                user.Name,
                Families = Shelves.Families.Select(f => new { f.Key, f.Name }),
                Edits = new
                {
                    edits.Pinned, edits.Hidden, edits.ListsOn,
                    Own = edits.Own.Select(o => new { o.Key, o.Title, o.Kind, Items = o.Items.Select(Item) }),
                },
                // Lists off for everyone, which can be switched on for this person
                ListsOff = lists.Where(l => !Shelves.IsListOn(l, ServerSettings.Current)).Select(l => new { l.File, l.Name, l.Section }),
                Movies = View(result.Movies),
                Series = View(result.Series),
                Built = result.Built,
                Hour = hour,
            });
        });

        admin.MapPut("/users/{id:guid}/shelves", async (Guid id, UserShelves edits, Database database, ShelfBuilder builder, RefreshService worker, CancellationToken ct) =>
        {
            await using var db = database.Open();
            var user = await db.Users.FirstOrDefaultAsync(u => u.UserId == id, ct);
            if (user is null) return Results.NotFound();
            foreach (var own in edits.Own)
            {
                if (string.IsNullOrWhiteSpace(own.Key) || !own.Key.StartsWith("own:")) own.Key = "own:" + Guid.NewGuid().ToString("N")[..10];
                own.Title = string.IsNullOrWhiteSpace(own.Title) ? "Picked for you" : own.Title.Trim();
                own.Kind = own.Kind == MovieMetadata.SeriesKind ? MovieMetadata.SeriesKind : MovieMetadata.MovieKind;
                own.Items = own.Items.Distinct().ToList();
            }
            edits.Pinned = edits.Pinned.Distinct().ToList();
            edits.Hidden = edits.Hidden.Where(h => !edits.Pinned.Contains(h)).Distinct().ToList();
            edits.ListsOn = edits.ListsOn.Distinct().ToList();
            user.Shelves = edits.ToJson();
            await db.SaveChangesAsync(ct);
            builder.Forget(id);
            worker.Wake();
            return Results.Ok(edits);
        });
    }

    private static int TimeZoneHour()
    {
        try { return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin")).Hour; }
        catch (TimeZoneNotFoundException) { return DateTime.UtcNow.Hour; }
    }
}
