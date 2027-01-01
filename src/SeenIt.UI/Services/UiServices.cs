using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;
using SeenIt.Contracts;

namespace SeenIt.UI.Services;

public static class UiServices
{
    /// <summary>Registers everything the shared UI needs. Hosts add an HttpClient base address and, optionally, an ITokenStore.</summary>
    public static IServiceCollection AddSeenItUi(this IServiceCollection services, Uri apiBase, HttpMessageHandler? handler = null)
    {
        services.AddAuthorizationCore();
        services.AddCascadingAuthenticationState();
        services.AddScoped(_ => handler is null ? new HttpClient { BaseAddress = apiBase } : new HttpClient(handler, disposeHandler: false) { BaseAddress = apiBase });
        services.AddScoped<TokenManager>();
        services.AddScoped<ApiClient>();
        services.AddScoped<SessionState>();
        services.AddScoped<AuthenticationStateProvider>(sp => sp.GetRequiredService<SessionState>());
        services.AddScoped<Toasts>();
        services.AddScoped<RankState>();
        services.AddScoped<Confirm>();
        services.AddScoped<BadgeScores>();
        services.AddScoped<WatchlistNudge>();
        services.AddScoped<ContextMenu>();
        services.AddScoped<ThemeService>();
        services.AddScoped<ConnectivityState>();
        if (services.All(s => s.ServiceType != typeof(IOfflineStore)))
            services.AddSingleton<IOfflineStore, NoOfflineStore>();
        if (services.All(s => s.ServiceType != typeof(IPlatform)))
            services.AddScoped<IPlatform, BrowserPlatform>();
        if (services.All(s => s.ServiceType != typeof(IServerConfig)))
            services.AddSingleton<IServerConfig>(new FixedServerConfig(apiBase.ToString()));
        if (services.All(s => s.ServiceType != typeof(ITokenStore)))
            services.AddScoped<ITokenStore, BrowserTokenStore>();
        return services;
    }
}

public static class Img
{
    private const string Base = "https://image.tmdb.org/t/p/";
    public static string? Poster(string? path, string size = "w342") => path is null ? null : Base + size + path;
    public static string? Backdrop(string? path, string size = "w1280") => path is null ? null : Base + size + path;
    /// <summary>A TMDB profile picture; a full address (a TVmaze photo, for someone TMDB doesn't know) is used as it is.</summary>
    public static string? Profile(string? path) => path is null ? null : path.StartsWith("http", StringComparison.Ordinal) ? path : Base + "w185" + path;
    public static string? Still(string? path) => path is null ? null : Base + "w300" + path;

    /// <summary>Poster sizes for srcset: the browser takes the smallest that's sharp on this screen.</summary>
    public static string? PosterSet(string? path, params int[] widths) =>
        path is null ? null : string.Join(", ", (widths.Length > 0 ? widths : [185, 342, 500]).Select(w => $"{Base}w{w}{path} {w}w"));

    /// <summary>
    /// A backdrop as CSS variables: phones get the 780-wide image (it's under a dark shade anyway,
    /// and half the download), wider screens the 1280. See .bg-responsive in seenit.css.
    /// </summary>
    public static string BackdropStyle(string? path) =>
        path is null ? "" : $"--bg-sm:url('{Base}w780{path}'); --bg-lg:url('{Base}w1280{path}')";
}

/// <summary>A filter that's on, as FilterBar shows it while its panel is shut: tap to turn it off.</summary>
public record FilterChip(string Label, Func<Task> Remove)
{
    public FilterChip(string label, Action remove) : this(label, () => { remove(); return Task.CompletedTask; }) { }
}

/// <summary>
/// Filters kept in the page's address (so Back returns to the same view, and they can be saved as a view):
/// write them all at once, and read them back as a query string for SavedViews.
/// </summary>
public static class UrlState
{
    public static void Write(NavigationManager nav, IEnumerable<(string Key, string? Value)> values) =>
        nav.NavigateTo(nav.GetUriWithQueryParameters(values.ToDictionary(v => v.Key, v => (object?)(string.IsNullOrWhiteSpace(v.Value) ? null : v.Value))), replace: true);

    /// <summary>The search box's text from the address, without fighting what's being typed (trailing spaces).</summary>
    public static string Find(string? param, string current) => param is null ? (current.Trim().Length > 0 ? "" : current) : param != current.Trim() ? param : current;

    public static string Query(IEnumerable<(string Key, string? Value)> values) =>
        string.Join('&', values.Where(v => !string.IsNullOrWhiteSpace(v.Value)).Select(v => $"{v.Key}={Uri.EscapeDataString(v.Value!)}"));
}

public static class Fmt
{
    public static string Href(MediaType type, int id) => type == MediaType.Movie ? $"movie/{id}" : $"show/{id}";
    public static string UserHref(string userName) => $"u/{Uri.EscapeDataString(userName)}";
    public static string CompareHref(string a, string b) => $"compare/{Uri.EscapeDataString(a)}/{Uri.EscapeDataString(b)}";
    public static string EpisodeHref(int showId, int? season, int? episode) => $"show/{showId}/season/{season}/episode/{episode}";
    public static string CalHref(CalendarEntry c) => c.Type == MediaType.Episode ? EpisodeHref(c.TmdbId, c.SeasonNumber, c.EpisodeNumber) : Href(c.Type, c.TmdbId);
    /// <summary>The line under a movie or new series on the calendar: "Movie release · Christopher Nolan".</summary>
    public static string CalKind(CalendarEntry c) => (c.Type == MediaType.Show ? "New series" : "Movie release") + (c.Via is { } v ? " · " + v : "");

    /// <summary>Request body for a single play from a dialog choice.</summary>
    /// <summary>
    /// What a quick "mark watched" records straight away (Settings → Tracking: right now, or the release date once it's
    /// out), or null when that setting asks. Buttons record it themselves rather than opening the dialog first: opening
    /// it redraws the whole page before anything is sent.
    /// </summary>
    /// <summary>What a row of posters shows, for Frozen: the titles, and which you've seen or have on your watchlist.</summary>
    public static string RowKey(IEnumerable<MediaSummary>? items) => items is null ? "" :
        string.Join(',', items.Select(m => $"{(int)m.Type}{m.TmdbId}{(m.Watched == true ? "w" : "")}{(m.OnWatchlist == true ? "l" : "")}"));

    public static WatchChoice? InstantWatch(DateOnly? released) => Prefs.WatchDefault switch
    {
        WatchDefault.Ask => null,
        WatchDefault.ReleaseDate when released is { } rd && rd <= DateOnly.FromDateTime(DateTime.Today) => new WatchChoice(WatchTime.ReleaseDate),
        _ => new WatchChoice(WatchTime.Now),
    };

    public static WatchRequest Watch(MediaType type, int id, WatchChoice c, int? season = null, int? episode = null) =>
        new(type, id, season, episode, c.At, c.When, c.With);

    /// <summary>How the signed-in user gives and sees ratings (stored as 1–10 either way).</summary>
    public static RatingScale Scale { get; set; }
    public static bool FiveStars => Scale == RatingScale.FiveStars;
    private static readonly System.Globalization.CultureInfo Inv = System.Globalization.CultureInfo.InvariantCulture;

    /// <summary>A rating in the user's scale: "8/10", "8.1/10" or "4/5".</summary>
    public static string Rating(double r) => Thumb(r) ? Stars(r) : FiveStars ? $"{Stars(r)}/5" : $"{Stars(r)}/10";
    /// <summary>Shown as 👍/👎: a thumbs rating (whoever's it is), or any rating for someone who rates in thumbs.</summary>
    public static bool Thumb(double r) => RatingThumbs.Is(r) || Scale == RatingScale.Thumbs;
    /// <summary>The number alone: "8", "8.1" (decimals), or "4.5" in stars; 👍/👎 for thumbs.</summary>
    public static string Stars(double r) => Thumb(r) ? RatingThumbs.Emoji(r) : Scale switch
    {
        RatingScale.FiveStars => (r / 2).ToString("0.#", Inv),
        RatingScale.Decimal => r.ToString("0.0", Inv),
        _ => r.ToString("0.#", Inv),   // whole numbers, unless a friend rated in decimals
    };
    /// <summary>Poster badge: "★ 8", "★ 8.1" or "★ 4.5".</summary>
    public static string RatingBadge(double r) => Thumb(r) ? RatingThumbs.Emoji(r) : $"★ {Stars(r)}";
    /// <summary>An average or difference of 1–10 ratings, in the user's scale.</summary>
    public static string Avg(double v) => (FiveStars ? v / 2 : v).ToString("0.0");
    /// <summary>Rating distribution buckets labeled "1".."10", relabeled for stars.</summary>
    public static IReadOnlyList<CountBucket> RatingBuckets(IReadOnlyList<CountBucket> b) =>
        FiveStars ? b.Select(x => int.TryParse(x.Label, out var n) ? x with { Label = Stars(n) } : x).ToList() : b;

    /// <summary>Toast text after "everything up to here".</summary>
    public static string Through(int added, WatchChoice c) =>
        added == 0 ? "Already watched all of those" : $"Marked {added} episode{(added == 1 ? "" : "s")} watched{When(c)}";

    /// <summary>Whether an "Up to here" button makes sense: not on a show's very first episode.</summary>
    public static bool CanThrough(int season, int episode) => !(season <= 1 && episode <= 1);

    /// <summary>Toast text for a watch choice, e.g. "on 3 Feb 2024".</summary>
    public static string When(WatchChoice c) => c.When switch
    {
        WatchTime.ReleaseDate => " (release date)",
        WatchTime.Unknown => " (date unknown)",
        WatchTime.Custom when c.At is { } at => $" on {(at.LocalDateTime).ToString(Fmt.DateLong)}",
        _ => "",
    } + (c.With is { Count: > 0 } w ? $" with {string.Join(" and ", w)}" : "");

    public static string PlayedAt(DateTimeOffset d) =>
        WatchDates.IsUnknown(d) ? "Date unknown" : d.ToLocalTime().ToString(Fmt.DateTimeLong);
    public static string Source(WatchSource s) => WatchSources.Name(s);
    /// <summary>Whether a play gets its "Letterboxd"/"Jellyfin" tag: not for ones logged by hand, nor when the user hides them.</summary>
    public static bool ShowsSource(WatchSource s) => s != WatchSource.Manual && !Prefs.HidePlaySources;
    /// <summary>An episode's label in the user's style: S02E05, 2x05, or Season 2, Episode 5.</summary>
    public static string Ep(int? s, int? e) => Prefs.EpisodeStyle switch
    {
        EpisodeStyle.Cross => $"{s}x{e:00}",
        EpisodeStyle.Long => s == 0 ? $"Special {e}" : $"Season {s}, Episode {e}",
        _ => $"S{s:00}E{e:00}",
    };
    public static string Runtime(int? minutes) => minutes is null or 0 ? "" : minutes < 60 ? $"{minutes}m" : $"{minutes / 60}h {minutes % 60}m";

    /// <summary>Display, tracking and privacy choices (set from the signed-in profile).</summary>
    public static UserPrefs Prefs { get; set; } = UserPrefs.Default;
    /// <summary>Settings → Display → Scores: whether this source's score shows for this kind of title.</summary>
    public static bool ShowsScore(string source, MediaType type, bool season = false) => Prefs.ShowsScore(source, UserPrefs.Kind(type, season));
    /// <summary>Whether scores start blurred (until tapped) for something you have or haven't watched.</summary>
    public static bool HideScores(bool watched) => Prefs.ScoreSpoilers == ScoreSpoilers.Always || (Prefs.ScoreSpoilers == ScoreSpoilers.Unwatched && !watched);

    // Date and time patterns in the user's style ("Nov 6, 2026" / "6 Nov 2026" / "2026-11-06", 12/24-hour clock).
    public static string DateLong => Prefs.DateStyle switch { DateStyle.DayFirst => "d MMM yyyy", DateStyle.Iso => "yyyy-MM-dd", _ => "MMM d, yyyy" };
    public static string DateShort => Prefs.DateStyle switch { DateStyle.DayFirst => "d MMM", DateStyle.Iso => "MM-dd", _ => "MMM d" };
    public static string DateFull => Prefs.DateStyle switch { DateStyle.DayFirst => "d MMMM yyyy", DateStyle.Iso => "yyyy-MM-dd", _ => "MMMM d, yyyy" };
    public static string TimeOnly => Prefs.Clock24 ? "HH:mm" : "h:mm tt";
    public static string DateTimeLong => Prefs.DateStyle == DateStyle.Iso ? $"yyyy-MM-dd {TimeOnly}" : $"{DateLong}, {TimeOnly}";
    public static string DayShort => Prefs.DateStyle switch { DateStyle.DayFirst => "ddd d MMM", DateStyle.Iso => "ddd MM-dd", _ => "ddd, MMM d" };
    public static string DayLong => Prefs.DateStyle switch { DateStyle.DayFirst => "dddd d MMMM", DateStyle.Iso => "dddd MM-dd", _ => "dddd, MMM d" };
    public static string DayLongYear => Prefs.DateStyle switch { DateStyle.DayFirst => "dddd d MMMM yyyy", DateStyle.Iso => "dddd yyyy-MM-dd", _ => "dddd, MMM d, yyyy" };
    /// <summary>The first day of the week for calendars and weekday charts.</summary>
    public static DayOfWeek WeekStart => Prefs.WeekStartsMonday ? DayOfWeek.Monday : DayOfWeek.Sunday;

    /// <summary>Weekday chart buckets (Sun…Sat from the server) in the user's week order.</summary>
    public static IReadOnlyList<CountBucket> WeekOrder(IReadOnlyList<CountBucket> days) =>
        Prefs.WeekStartsMonday && days.Count == 7 && days[0].Label.StartsWith("Sun") ? [.. days.Skip(1), days[0]] : days;

    /// <summary>The user's choice for long durations: days and hours, or hours, either with minutes or without.</summary>
    public static TimeFormat Time { get; set; }

    /// <summary>"48d 7h", "1,159h", "48d 7h 23m" or "1,159h 23m" (the user's choice) from a day up; "5h 12m" below that.</summary>
    public static string Duration(long minutes) => minutes >= 1440 ? Long(minutes, Time) : Short(minutes);
    private static bool InHours(TimeFormat f) => f is TimeFormat.Hours or TimeFormat.HoursMinutes;

    private static string Short(long minutes) => minutes >= 60 ? $"{minutes / 60}h {minutes % 60}m" : $"{minutes}m";
    private static string Long(long minutes, TimeFormat f) => f switch
        {
            TimeFormat.Hours => $"{minutes / 60:N0}h",
            TimeFormat.HoursMinutes => $"{minutes / 60:N0}h {minutes % 60}m",
            TimeFormat.DaysHoursMinutes => $"{minutes / 1440:N0}d {minutes % 1440 / 60}h {minutes % 60}m",
            _ => $"{minutes / 1440:N0}d {minutes % 1440 / 60}h",
        };

    /// <summary>
    /// Hover text for a duration of a day or more, in the other format: "2d 1h" → "49 hours",
    /// "49h" → "2 days 1 hour". Null below a day.
    /// </summary>
    public static string? HoursTip(long minutes)
    {
        if (minutes < 1440) return null;
        var tip = InHours(Time) ? $"{minutes / 1440:N0} day{(minutes / 1440 == 1 ? "" : "s")} {minutes % 1440 / 60} hour{(minutes % 1440 / 60 == 1 ? "" : "s")}"
            : $"{minutes / 60:N0} hours";
        return Time is TimeFormat.HoursMinutes or TimeFormat.DaysHoursMinutes ? $"{tip} {minutes % 60} minute{(minutes % 60 == 1 ? "" : "s")}" : tip;
    }

    private static readonly System.Text.RegularExpressions.Regex DaysRe = new(@"([\d,]+)d (\d+)h(?: (\d+)m)?");
    private static readonly System.Text.RegularExpressions.Regex HoursRe = new(@"^~?([\d,]+)h(?: (\d+)m)?$");
    /// <summary>The same, for text holding a duration (stat boxes, table cells).</summary>
    public static string? HoursTip(string? text)
    {
        if (text is null) return null;
        if (DaysRe.Match(text) is { Success: true } d) return HoursTip((long.Parse(d.Groups[1].Value.Replace(",", "")) * 24 + long.Parse(d.Groups[2].Value)) * 60
                                                                     + (d.Groups[3].Success ? long.Parse(d.Groups[3].Value) : 0));
        if (HoursRe.Match(text.Trim()) is { Success: true } h && long.TryParse(h.Groups[1].Value.Replace(",", ""), out var hours))
            return HoursTip(hours * 60 + (h.Groups[2].Success ? long.Parse(h.Groups[2].Value) : 0));
        return null;
    }

    /// <summary>Whether a cast's "N episodes" is blurred (Settings → Spoilers): for every show you haven't finished,
    /// or only ones you're partway through. A show you've finished never is.</summary>
    public static bool BlurCounts(bool partway, bool finished) =>
        Prefs.BlurAllEpisodeCounts ? !finished : Prefs.BlurEpisodeCounts && partway;

    /// <summary>
    /// When something that long would be over if started now, in local time: "9:40 PM" today, "tomorrow 1:15 AM",
    /// a weekday within the week, a date after that.
    /// </summary>
    public static string FinishAt(long minutes) => EndTime(DateTimeOffset.Now.AddMinutes(minutes));

    /// <summary>A moment later on, in local time: "9:40 PM" today, "tomorrow 1:15 AM", a weekday within the week, a date after that.</summary>
    public static string EndTime(DateTimeOffset at)
    {
        var now = DateTime.Now;
        var end = at.ToLocalTime().DateTime;
        var time = end.ToString(TimeOnly);
        var days = (end.Date - now.Date).Days;
        return days switch
        {
            0 => time,
            1 => $"tomorrow {time}",
            < 7 => $"{end:dddd} {time}",
            _ => $"{end.ToString(DateShort)}, {time}",
        };
    }

    /// <summary>The full date and time, for hovering over a relative one ("3d ago").</summary>
    public static string Exact(DateTimeOffset when) =>
        WatchDates.IsUnknown(when) ? "Date unknown" : when.ToLocalTime().ToString($"{DayLongYear}, {TimeOnly}");

    /// <summary>A wait in days, said naturally: "same day", "3 days", "4 months", "2 years".</summary>
    public static string WaitDays(int d) => d switch { 0 => "same day", 1 => "1 day", < 60 => $"{d} days", < 730 => $"{Math.Round(d / 30.4)} months", _ => $"{Math.Round(d / 365.25)} years" };

    /// <summary>A compact "how long ago" for a corner label: 5m, 4h, 3d, then Nov 19 (with the year if it's not this one).</summary>
    public static string Ago(DateTimeOffset when)
    {
        if (WatchDates.IsUnknown(when)) return "?";
        var d = DateTimeOffset.Now - when;
        var local = when.ToLocalTime();
        if (d.TotalMinutes < -1) return local.ToString(local.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy");
        if (d.TotalMinutes < 1) return "now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes}m";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours}h";
        if (d.TotalDays < 7) return $"{(int)d.TotalDays}d";
        return local.ToString(local.Year == DateTime.Now.Year ? "MMM d" : "MMM d, yyyy");
    }

    public static string Relative(DateTimeOffset when)
    {
        if (WatchDates.IsUnknown(when)) return "date unknown";
        var d = DateTimeOffset.Now - when;
        if (d.TotalMinutes < -1) return when.ToLocalTime().ToString(Fmt.DateLong); // logged ahead of time
        if (d.TotalMinutes < 1) return "just now";
        if (d.TotalHours < 1) return $"{(int)d.TotalMinutes}m ago";
        if (d.TotalDays < 1) return $"{(int)d.TotalHours}h ago";
        if (d.TotalDays < 7) return $"{(int)d.TotalDays}d ago";
        return when.ToLocalTime().ToString(Fmt.DateLong);
    }

    /// <summary>Time until a release day: "today", "tomorrow", "in 5 days", "in 3 weeks", "in 2 months". Null once it's past.</summary>
    public static string? Countdown(DateOnly d)
    {
        var days = d.DayNumber - DateOnly.FromDateTime(DateTime.Now).DayNumber;
        return days switch
        {
            < 0 => null,
            0 => "today",
            1 => "tomorrow",
            < 14 => $"in {days} days",
            < 60 => $"in {(int)Math.Round(days / 7.0)} weeks",
            < 365 => $"in {(int)Math.Round(days / 30.4)} months",
            _ => $"in {days / 365} year{(days / 365 == 1 ? "" : "s")}{(days % 365 / 30 is > 0 and var m ? $" {m} month{(m == 1 ? "" : "s")}" : "")}",
        };
    }

    /// <summary>With an exact air time: "in 25 minutes", "in 5 hours" up to a day and a half out, then by day.</summary>
    public static string? Countdown(DateTimeOffset at)
    {
        var left = at - DateTimeOffset.Now;
        if (left < TimeSpan.Zero) return null;
        if (left < TimeSpan.FromMinutes(60)) return $"in {Math.Max(1, (int)left.TotalMinutes)} minute{((int)left.TotalMinutes == 1 ? "" : "s")}";
        if (left < TimeSpan.FromHours(36)) return $"in {(int)Math.Round(left.TotalHours)} hours";
        return Countdown(DateOnly.FromDateTime(at.LocalDateTime));
    }

    /// <summary>"9:00 PM on HBO", "9:00 PM", "on HBO", or null.</summary>
    public static string? AirTime(DateTimeOffset? at, string? network) => (at, network) switch
    {
        ({ } a, { Length: > 0 } n) => $"{(a.ToLocalTime()).ToString(Fmt.TimeOnly)} on {n}",
        ({ } a, _) => a.ToLocalTime().ToString(Fmt.TimeOnly),
        (null, { Length: > 0 } n) => $"on {n}",
        _ => null,
    };

    /// <summary>The short date to show beside a <see cref="Day"/> heading: only when the heading is "Today", "Tomorrow" or "Yesterday".</summary>
    public static string? DayNote(DateOnly d)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        return Math.Abs(d.DayNumber - today.DayNumber) <= 1 ? d.ToString(DateShort) : null;
    }

    public static string Day(DateOnly d)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (d == today) return "Today";
        if (d == today.AddDays(1)) return "Tomorrow";
        if (d == today.AddDays(-1)) return "Yesterday";
        return d.Year == today.Year ? d.ToString(DayLong) : d.ToString(DayLongYear);
    }
}

public static class TextMatch
{
    /// <summary>Whether the title contains the query, ignoring case, accents and punctuation. An empty query matches everything.</summary>
    public static bool Contains(string title, string? query)
    {
        var q = Fold(query);
        return q.Length == 0 || Fold(title).Contains(q, StringComparison.Ordinal);
    }

    /// <summary>The whole title equals the query, ignoring case, accents and punctuation ("exact match").</summary>
    public static bool Same(string title, string? query)
    {
        var q = Fold(query);
        return q.Length > 0 && Fold(title) == q;
    }

    private static string Fold(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var c in s.Replace("&", " and ").Normalize(System.Text.NormalizationForm.FormD))
        {
            if (char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }
}

/// <summary>Little pop-up confirmations ("Added to watchlist").</summary>
public class Toasts
{
    public record Toast(Guid Id, string Message, bool Error, Func<Task>? Undo = null, string? ActionLabel = null);
    private readonly List<Toast> _items = [];
    public IReadOnlyList<Toast> Items => _items;
    public event Action? Changed;

    /// <param name="undo">Shows an Undo button that runs this (stays up longer so there's time to tap it).</param>
    public void Show(string message, bool error = false, Func<Task>? undo = null) => Add(new Toast(Guid.NewGuid(), message, error, undo));

    /// <summary>A toast with its own button ("Remove") instead of Undo.</summary>
    public void Offer(string message, string label, Func<Task> action) => Add(new Toast(Guid.NewGuid(), message, false, action, label));

    private void Add(Toast t)
    {
        var undo = t.Undo; var error = t.Error;
        _items.Add(t);
        Changed?.Invoke();
        _ = Task.Delay(undo is not null ? 7000 : error ? 5000 : 2800).ContinueWith(_ => Dismiss(t));
    }

    public void Dismiss(Toast t)
    {
        if (_items.Remove(t)) Changed?.Invoke();
    }

    public async Task UndoAsync(Toast t)
    {
        if (t.Undo is not { } undo) return;
        Dismiss(t);
        try
        {
            await undo();
            if (t.ActionLabel is null) Show("Undone");
        }
        catch (Exception ex) { Error(ex); }
    }

    public void Error(Exception ex) => Show(ex is ApiException ? ex.Message : "Something went wrong.", error: true);
}


/// <summary>
/// Scores for poster badges from a site other than TMDB (Settings → Display → Scores). Cards ask
/// for their title; requests made in the same moment go to the server as one batch per source.
/// </summary>
public sealed class BadgeScores(ApiClient api)
{
    private static readonly TimeSpan RetryMissing = TimeSpan.FromMinutes(2);
    private readonly Dictionary<(string, MediaType, int), BadgeScore> known = [];
    private readonly Dictionary<(string, MediaType, int), DateTimeOffset> missing = [];
    private readonly Dictionary<string, (HashSet<BadgeTitle> Titles, TaskCompletionSource Done)> pending = [];

    public BadgeScore? Get(string source, MediaType type, int tmdbId) => known.GetValueOrDefault((source, type, tmdbId));

    public Task LoadAsync(string source, MediaType type, int tmdbId)
    {
        var key = (source, type, tmdbId);
        if (known.ContainsKey(key) || missing.TryGetValue(key, out var at) && DateTimeOffset.UtcNow - at < RetryMissing) return Task.CompletedTask;
        if (!pending.TryGetValue(source, out var batch))
        {
            batch = ([], new TaskCompletionSource());
            pending[source] = batch;
            _ = FlushAsync(source);
        }
        batch.Titles.Add(new BadgeTitle(type, tmdbId));
        return batch.Done.Task;
    }

    private async Task FlushAsync(string source)
    {
        await Task.Delay(50);   // let the rest of the row ask too
        var (titles, done) = pending[source];
        pending.Remove(source);
        try
        {
            var got = await api.BadgesAsync(new BadgeRequest(source, [.. titles]));
            foreach (var b in got) known[(source, b.Type, b.TmdbId)] = b;
            foreach (var t in titles.Where(t => !known.ContainsKey((source, t.Type, t.TmdbId)))) missing[(source, t.Type, t.TmdbId)] = DateTimeOffset.UtcNow;
        }
        catch { /* badges are a nicety */ }
        done.TrySetResult();
    }

    public static string Format(BadgeScore b) => b.Percent ? $"{b.Value:0}%" : b.Max >= 100 ? $"{b.Value:0}" : b.Value.ToString("0.0");
}

/// <summary>
/// "Ask" for Settings → Tracking → watchlist: after marking something watched that's still on your
/// watchlist, offers to take it off.
/// </summary>
public sealed class WatchlistNudge
{
    private readonly ApiClient api;
    private readonly Toasts toasts;
    public WatchlistNudge(ApiClient api, Toasts toasts)
    {
        this.api = api;
        this.toasts = toasts;
        api.Watched += OnWatched;
    }

    private async Task OnWatched(MediaType type, int tmdbId)
    {
        if (Fmt.Prefs.WatchlistOnWatch != WatchlistOnWatch.Ask) return;
        var kind = type == MediaType.Movie ? MediaType.Movie : MediaType.Show;
        try
        {
            if (!await api.OnWatchlistAsync(kind, tmdbId)) return;
            toasts.Offer(kind == MediaType.Movie ? "This movie is still on your watchlist." : "This show is still on your watchlist.", "Remove",
                async () => { await api.RemoveFromWatchlistAsync(kind, tmdbId); toasts.Show("Removed from watchlist"); });
        }
        catch { /* offline or similar: no prompt */ }
    }
}

/// <summary>Movie ranking's current pair, per ranking, for the app session: opening a movie and coming back shows the
/// same two again instead of a new pair.</summary>
public sealed class RankState
{
    private readonly Dictionary<string, RankPair> pairs = [];
    public static string Key(RankScope scope, DateOnly? from, DateOnly? to) => $"{scope}:{from}:{to}";
    public RankPair? Get(string key) => pairs.GetValueOrDefault(key);
    public void Set(string key, RankPair? pair) { if (pair is null) pairs.Remove(key); else pairs[key] = pair; }
    public void Clear() => pairs.Clear();
}
