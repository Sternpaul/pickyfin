using System.Globalization;

namespace Pickyfin.Server.Curation;

/// <summary>
/// Times of the year that change which shelves come up: the season, holidays (as kept in
/// Germany), film festivals, and the admin's own. A moment can have a shelf of its own (pinned
/// to the top for the big ones: Christmas, Halloween), and makes shelves and lists that share
/// its tags or words weigh more.
/// </summary>
public sealed record Moment(
    string Key, string Name, string? ShelfTitle, bool Pinned,
    string[] Subcategories, string[] Moods, string[] Occasions, string[] Keywords, string[] ListWords,
    double Boost)
{
    /// <summary>A title belongs to the moment's own shelf: one of its kinds or keywords (moods and occasions only weigh).</summary>
    public bool Defines(Data.Models.MovieMetadata m) =>
        m.SubcategorySet.Items.Any(s => Subcategories.Contains(s, StringComparer.OrdinalIgnoreCase))
        || m.KeywordSet.Items.Any(k => Keywords.Contains(k, StringComparer.OrdinalIgnoreCase));
}

public static class Moments
{
    /// <summary>Every built-in moment, for the admin page (key, name, when).</summary>
    public static readonly IReadOnlyList<(string Key, string Name, string When)> BuiltIn = new[]
    {
        ("christmas", "Advent and Christmas", "1st Advent Sunday to Dec 26, pinned"),
        ("silvester", "Silvester", "Dec 27 to Jan 1"),
        ("karneval", "Karneval / Fasching", "Weiberfastnacht to Ash Wednesday"),
        ("valentine", "Valentine's", "Feb 7 to 14"),
        ("easter", "Easter", "Maundy Thursday to Easter Monday"),
        ("halloween", "Halloween", "October, pinned"),
        ("awards", "Award season", "Jan 15 to Mar 15"),
        ("berlinale", "Berlinale", "Feb 10 to 25"),
        ("cannes", "Cannes", "May 10 to 28"),
        ("venice", "Venice", "Aug 26 to Sep 10"),
        ("tiff", "Toronto (TIFF)", "Sep 4 to 18"),
        ("seasons", "Seasons", "winter, spring, summer, autumn"),
    };

    private static readonly string[] None = Array.Empty<string>();

    /// <summary>The moments on this day, strongest first.</summary>
    public static List<Moment> Active(DateOnly day, ServerSettings s)
    {
        var off = s.MomentsOff.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var list = new List<Moment>();
        void Add(Moment m) { if (!off.Contains(m.Key)) list.Add(m); }
        var y = day.Year;

        var advent = FirstAdvent(y);
        if (day >= advent && day <= new DateOnly(y, 12, 26))
            Add(new("christmas", "Advent and Christmas", "Christmas", true,
                new[] { "Christmas" }, new[] { "cozy", "heartwarming" }, new[] { "family" },
                new[] { "christmas", "christmas eve", "santa claus", "christmas party", "christmas tree" }, new[] { "christmas" }, 3));
        if ((day.Month == 12 && day.Day >= 27) || (day.Month == 1 && day.Day == 1))
            Add(new("silvester", "Silvester", "For Silvester", false,
                None, new[] { "feel-good", "funny", "playful" }, new[] { "with friends" },
                new[] { "new year's eve", "new year", "party" }, None, 2));

        var easter = Easter(y);
        var ashWednesday = easter.AddDays(-46);
        if (day >= ashWednesday.AddDays(-6) && day <= ashWednesday)
            Add(new("karneval", "Karneval / Fasching", "Comedies for Karneval", false,
                new[] { "Slapstick", "Parody", "Buddy Comedy", "Teen Comedy", "Absurdist" }, new[] { "funny", "absurd", "playful" }, new[] { "with friends" },
                new[] { "carnival", "costume party" }, None, 2));
        if (day.Month == 2 && day.Day >= 7 && day.Day <= 14)
            Add(new("valentine", "Valentine's", "For Valentine's", false,
                new[] { "Romantic Comedy", "Romantic Drama" }, new[] { "romantic" }, new[] { "date night" },
                new[] { "valentine's day", "romance" }, new[] { "romance", "romantic" }, 2));
        if (day >= easter.AddDays(-3) && day <= easter.AddDays(1))
            Add(new("easter", "Easter", "For Easter", false,
                new[] { "Animated Family", "Fairy Tale" }, new[] { "feel-good", "heartwarming", "uplifting" }, new[] { "family" },
                new[] { "easter", "easter bunny" }, None, 1.6));
        if (day.Month == 10)
            Add(new("halloween", "Halloween", "Halloween", true,
                new[] { "Supernatural Horror", "Folk Horror", "Slasher", "Zombie", "Vampire", "Monster Movie", "Horror Comedy", "Psychological Horror", "Body Horror", "Cosmic Horror" },
                new[] { "eerie", "chilling" }, None, new[] { "halloween", "haunted house", "witch" }, new[] { "horror", "halloween" }, 3));
        if ((day.Month == 1 && day.Day >= 15) || day.Month == 2 || (day.Month == 3 && day.Day <= 15))
            Add(new("awards", "Award season", null, false, None, None, None, None, new[] { "oscar", "best picture", "academy" }, 1.8));
        if (day.Month == 2 && day.Day >= 10 && day.Day <= 25)
            Add(new("berlinale", "Berlinale", null, false, None, None, None, None, new[] { "golden bear", "berlin" }, 2.5));
        if (day.Month == 5 && day.Day >= 10 && day.Day <= 28)
            Add(new("cannes", "Cannes", null, false, None, None, None, None, new[] { "palme", "cannes" }, 2.5));
        if ((day.Month == 8 && day.Day >= 26) || (day.Month == 9 && day.Day <= 10))
            Add(new("venice", "Venice", null, false, None, None, None, None, new[] { "golden lion", "venice" }, 2.5));
        if (day.Month == 9 && day.Day >= 4 && day.Day <= 18)
            Add(new("tiff", "Toronto (TIFF)", null, false, None, None, None, None, new[] { "tiff", "toronto", "people's choice" }, 2.5));

        if (!off.Contains("seasons")) list.Add(Season(day));
        list.AddRange(Custom(day, s.CustomMoments));
        return list.OrderByDescending(m => m.Pinned).ThenByDescending(m => m.Boost).ToList();
    }

    /// <summary>The season (northern hemisphere, by month), with a shelf of titles set in it.</summary>
    public static Moment Season(DateOnly day) => day.Month switch
    {
        12 or 1 or 2 => new("winter", "Winter", "Winter evenings", false,
            None, new[] { "cozy", "heartwarming", "melancholic", "contemplative" }, None,
            new[] { "snow", "winter", "ski", "blizzard", "snowstorm" }, None, 1.3),
        3 or 4 or 5 => new("spring", "Spring", "Spring feelings", false,
            new[] { "Romantic Comedy", "Coming-of-Age" }, new[] { "uplifting", "hopeful", "feel-good", "romantic" }, None,
            new[] { "spring" }, None, 1.3),
        6 or 7 or 8 => new("summer", "Summer", "Summer films", false,
            new[] { "Adventure", "Road Movie" }, new[] { "feel-good", "thrilling", "playful" }, None,
            new[] { "summer", "beach", "summer vacation", "road trip", "summer camp" }, None, 1.3),
        _ => new("autumn", "Autumn", "Autumn evenings", false,
            new[] { "Detective Mystery", "Whodunit" }, new[] { "atmospheric", "melancholic", "eerie", "contemplative" }, None,
            new[] { "autumn", "fall" }, None, 1.3),
    };

    /// <summary>"Name; MM-DD; MM-DD; tag, tag": active from the first day to the second (across New Year too).</summary>
    public static IEnumerable<Moment> Custom(DateOnly day, string? lines)
    {
        foreach (var raw in (lines ?? "").Split('\n'))
        {
            var parts = raw.Split(';').Select(p => p.Trim()).ToArray();
            if (parts.Length < 4 || parts[0].Length == 0) continue;
            if (!TryDay(parts[1], out var from) || !TryDay(parts[2], out var to)) continue;
            var today = (day.Month, day.Day);
            var inside = from.CompareTo(to) <= 0 ? today.CompareTo(from) >= 0 && today.CompareTo(to) <= 0
                : today.CompareTo(from) >= 0 || today.CompareTo(to) <= 0;
            if (!inside) continue;
            var tags = parts[3].Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).ToArray();
            var subs = tags.Select(Library.ClassificationVocabulary.CanonicalSubcategory).Where(t => t is not null).Select(t => t!).ToArray();
            var moods = tags.Select(Library.ClassificationVocabulary.CanonicalMood).Where(t => t is not null).Select(t => t!).ToArray();
            var occasions = tags.Select(Library.ClassificationVocabulary.CanonicalOccasion).Where(t => t is not null).Select(t => t!).ToArray();
            var keywords = tags.Where(t => !subs.Contains(t, StringComparer.OrdinalIgnoreCase) && !moods.Contains(t, StringComparer.OrdinalIgnoreCase) && !occasions.Contains(t, StringComparer.OrdinalIgnoreCase))
                .Select(t => t.ToLowerInvariant()).ToArray();
            yield return new Moment("custom:" + parts[0].ToLowerInvariant(), parts[0], parts[0], false, subs, moods, occasions, keywords, keywords, 2);
        }
    }

    private static bool TryDay(string text, out (int Month, int Day) day)
    {
        day = default;
        if (!DateTime.TryParseExact("2000-" + text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return false;
        day = (d.Month, d.Day);
        return true;
    }

    /// <summary>The first Sunday of Advent: four Sundays before Christmas.</summary>
    public static DateOnly FirstAdvent(int year)
    {
        var christmas = new DateOnly(year, 12, 25);
        var fourth = christmas.AddDays(-((int)christmas.DayOfWeek == 0 ? 7 : (int)christmas.DayOfWeek));
        return fourth.AddDays(-21);
    }

    /// <summary>Easter Sunday (Gregorian calendar).</summary>
    public static DateOnly Easter(int year)
    {
        int a = year % 19, b = year / 100, c = year % 100, d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3;
        int h = (19 * a + b - d - g + 15) % 30, i = c / 4, k = c % 4, l = (32 + 2 * e + 2 * i - h - k) % 7, m = (a + 11 * h + 22 * l) / 451;
        int month = (h + l - 7 * m + 114) / 31, dayOfMonth = (h + l - 7 * m + 114) % 31 + 1;
        return new DateOnly(year, month, dayOfMonth);
    }

    /// <summary>Today in Germany.</summary>
    public static DateOnly Today()
    {
        try { return DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin"))); }
        catch (TimeZoneNotFoundException) { return DateOnly.FromDateTime(DateTime.UtcNow); }
    }
}
