using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SeenIt.Contracts;
using SeenIt.Server.Data;
using SeenIt.Server.Tmdb;

namespace SeenIt.Server.Services;

/// <summary>
/// Exact air times, channels and earlier release dates from TVmaze's free API (TMDB only knows the day, and
/// dates a show by its TV airing even when it streams first). A show is matched once by its TVDB or IMDb id,
/// then its episodes' dates and times are copied onto the cached episodes.
/// </summary>
public class TvmazeService(AppDbContext db, TmdbClient tmdb, IHttpClientFactory http, IMemoryCache cache, ILogger<TvmazeService> log)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private sealed record TvmazeShow(int Id, TvmazeChannel? Network, TvmazeChannel? WebChannel, [property: System.Text.Json.Serialization.JsonPropertyName("_embedded")] TvmazeEmbedded? Embedded = null);
    private sealed record TvmazeEmbedded(List<TvmazeEpisode>? Episodes);
    private sealed record TvmazeChannel(string? Name);
    public sealed record TvmazeEpisode(int? Season, int? Number, string? Airdate, string? Airtime, string? Airstamp, string? Type);

    // Guest cast of one episode (TMDB's is often short or empty).
    public sealed record TvmazeGuest(TvmazePerson Person, TvmazeCharacter? Character);
    public sealed record TvmazePerson(int Id, string Name, TvmazeImage? Image, string? Birthday = null, string? Gender = null);
    public sealed record TvmazeCharacter(string? Name);
    public sealed record TvmazeImage(string? Medium, string? Original);
    private sealed record TvmazeEpisodeRef(int Id);

    /// <summary>Matches the show to TVmaze once (by its TVDB or IMDb id). False when TVmaze doesn't know it.</summary>
    private async Task<bool> EnsureIdAsync(HttpClient client, ShowMeta show, CancellationToken ct)
    {
        if (show.TvmazeId is not null) return true;
        var ids = await tmdb.GetExternalIdsAsync("tv", show.TmdbId, ct);
        TvmazeShow? found = null;
        if (ids?.TvdbId is { } tvdb) found = await GetAsync<TvmazeShow>(client, $"lookup/shows?thetvdb={tvdb}", ct);
        if (found is null && ids?.ImdbId is { Length: > 0 } imdb) found = await GetAsync<TvmazeShow>(client, $"lookup/shows?imdb={imdb}", ct);
        if (found is null) return false;
        show.TvmazeId = found.Id;
        show.AirNetwork = Trim(found.Network?.Name ?? found.WebChannel?.Name);
        return true;
    }

    private sealed record TvmazeCastCredit([property: System.Text.Json.Serialization.JsonPropertyName("_embedded")] TvmazeCreditShow? Embedded);
    private sealed record TvmazeCreditShow(TvmazeShowName? Show);
    private sealed record TvmazeShowName(string? Name);

    /// <summary>The names of the shows a TVmaze person has acted in (to tell namesakes apart), cached for a week.</summary>
    public async Task<List<string>> PersonShowsAsync(int personId, CancellationToken ct)
    {
        var key = $"tvmaze-person-shows:{personId}";
        if (cache.TryGetValue(key, out List<string>? hit) && hit is not null) return hit;
        var credits = await GetAsync<List<TvmazeCastCredit>>(http.CreateClient("tvmaze"), $"people/{personId}/castcredits?embed=show", ct);
        var shows = (credits ?? []).Select(c => c.Embedded?.Show?.Name).OfType<string>().Distinct().ToList();
        if (credits is not null) cache.Set(key, shows, TimeSpan.FromDays(7));
        return shows;
    }

    /// <summary>TVmaze's guest cast for one episode, cached for half a day. Empty when TVmaze doesn't have it.</summary>
    public async Task<List<TvmazeGuest>> GuestCastAsync(ShowMeta show, int season, int number, CancellationToken ct)
    {
        var key = $"tvmaze-guests:{show.TmdbId}:{season}:{number}";
        if (cache.TryGetValue(key, out List<TvmazeGuest>? hit) && hit is not null) return hit;
        var client = http.CreateClient("tvmaze");
        List<TvmazeGuest> guests = [];
        if (await EnsureIdAsync(client, show, ct))
        {
            await db.SaveChangesAsync(ct);
            if (await GetAsync<TvmazeEpisodeRef>(client, $"shows/{show.TvmazeId}/episodebynumber?season={season}&number={number}", ct) is { } ep)
                guests = await GetAsync<List<TvmazeGuest>>(client, $"episodes/{ep.Id}/guestcast", ct) ?? [];
        }
        cache.Set(key, guests, TimeSpan.FromHours(12));
        return guests;
    }

    /// <summary>Refreshes one show. Returns how many episodes got a time.</summary>
    public async Task<int> RefreshAsync(ShowMeta show, CancellationToken ct)
    {
        var client = http.CreateClient("tvmaze");
        show.TvmazeCheckedAt = DateTimeOffset.UtcNow;
        if (!await EnsureIdAsync(client, show, ct)) { await db.SaveChangesAsync(ct); return 0; }   // TVmaze doesn't know it; try again next time round

        // The show with its episodes in one call: whether it's on a TV network or only a streaming service decides
        // whether its dates can beat TMDB's (see Apply).
        var full = await GetAsync<TvmazeShow>(client, $"shows/{show.TvmazeId}?embed=episodes", ct);
        if (full is null) { await db.SaveChangesAsync(ct); return 0; }
        var cached = await db.Episodes.Where(e => e.ShowTmdbId == show.TmdbId && e.SeasonNumber > 0).ToListAsync(ct);
        var set = Apply(cached, full.Embedded?.Episodes ?? [], streamingOnly: full.Network is null && full.WebChannel is not null);
        await db.SaveChangesAsync(ct);
        return set;
    }

    /// <summary>
    /// Copies TVmaze's dates and times onto the cached episodes. Returns how many changed. For a show TVmaze lists
    /// only on a streaming service (Dexter: Resurrection on Paramount+), the episode's date becomes TVmaze's when
    /// that's a few days earlier than TMDB's TV-airing date (AirDates.Effective). For shows on a TV network the two
    /// sites often number episodes differently (Beavis and Butt-Head's half-hours came out a week apart), so
    /// TMDB's date stands. A time is only kept when TVmaze has one (a blank time comes back as a made-up noon UTC)
    /// and it falls within a day of the episode's date.
    /// </summary>
    public static int Apply(List<EpisodeMeta> cached, IEnumerable<TvmazeEpisode> episodes, bool streamingOnly)
    {
        var byKey = episodes.Where(e => e.Season is not null && e.Number is not null && e.Type is null or "regular")
            .GroupBy(e => (e.Season!.Value, e.Number!.Value)).ToDictionary(g => g.Key, g => g.First());
        var set = 0;
        foreach (var e in cached)
        {
            if (!byKey.TryGetValue((e.SeasonNumber, e.EpisodeNumber), out var tv)) continue;
            // Only kept for streaming-only shows: CatalogService recomputes the date from it on every TMDB refresh.
            var day = streamingOnly && DateOnly.TryParseExact(tv.Airdate, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) ? d : (DateOnly?)null;
            var tmdbDay = e.TmdbAirDate ?? e.AirDate;
            var airs = AirDates.Effective(tmdbDay, day);
            if (e.TvmazeAirDate != day || e.AirDate != airs || e.TmdbAirDate != tmdbDay) set++;
            e.TmdbAirDate = tmdbDay;
            e.TvmazeAirDate = day;
            e.AirDate = airs;

            DateTimeOffset? at = !string.IsNullOrWhiteSpace(tv.Airtime) && DateTimeOffset.TryParse(tv.Airstamp, out var stamp) ? stamp.ToUniversalTime() : null;
            // A day either way is just the time zone (10 PM Eastern is 3 AM UTC); more means the sources disagree, so show no time.
            if (at is { } a && e.AirDate is { } on && Math.Abs(DateOnly.FromDateTime(a.UtcDateTime).DayNumber - on.DayNumber) > 1) at = null;
            if (e.AirStamp != at) { e.AirStamp = at; set++; }
        }
        return set;
    }

    private async Task<T?> GetAsync<T>(HttpClient client, string path, CancellationToken ct) where T : class
    {
        using var resp = await client.GetAsync(path, ct);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        if (resp.StatusCode == (HttpStatusCode)429)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);   // TVmaze allows ~20 calls per 10 seconds
            return null;
        }
        if (!resp.IsSuccessStatusCode) { log.LogInformation("TVmaze {Path}: {Status}", path, (int)resp.StatusCode); return null; }
        return await JsonSerializer.DeserializeAsync<T>(await resp.Content.ReadAsStreamAsync(ct), Json, ct);
    }

    private static string? Trim(string? s) => s is null ? null : s.Length > 100 ? s[..100] : s;
}

/// <summary>Every few hours: air times for shows with episodes coming up that anyone follows.</summary>
public class TvmazeWorker(IServiceScopeFactory scopes, ILogger<TvmazeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(4), stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var tvmaze = scope.ServiceProvider.GetRequiredService<TvmazeService>();
                var today = DateOnly.FromDateTime(DateTime.UtcNow);
                var soon = today.AddDays(31);
                var followed = db.WatchEvents.Where(w => w.Type == MediaType.Episode).Select(w => w.TmdbId)
                    .Union(db.Watchlist.Where(w => w.Type == MediaType.Show).Select(w => w.TmdbId));
                var upcoming = db.Episodes.Where(e => e.AirDate >= today.AddDays(-1) && e.AirDate <= soon).Select(e => e.ShowTmdbId);
                var stale = DateTimeOffset.UtcNow.AddHours(-12);
                var shows = await db.Shows.Where(s => followed.Contains(s.TmdbId) && upcoming.Contains(s.TmdbId)
                        && (s.TvmazeCheckedAt == null || s.TvmazeCheckedAt < stale))
                    .OrderBy(s => s.TvmazeCheckedAt).Take(150).ToListAsync(stoppingToken);
                var timed = 0;
                foreach (var show in shows)
                {
                    try { timed += await tvmaze.RefreshAsync(show, stoppingToken); }
                    catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !stoppingToken.IsCancellationRequested)
                    { log.LogInformation("TVmaze refresh for {Show} failed: {Message}", show.Name, ex.Message); }
                    await Task.Delay(TimeSpan.FromMilliseconds(1100), stoppingToken);   // well under TVmaze's rate limit
                }
                if (shows.Count > 0) log.LogInformation("TVmaze: checked {Shows} shows, {Episodes} episode times updated", shows.Count, timed);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception ex) { log.LogError(ex, "TVmaze loop failed"); }
            await Task.Delay(TimeSpan.FromHours(6), stoppingToken);
        }
    }
}
