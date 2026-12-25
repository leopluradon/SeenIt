using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;

namespace SeenIt.Server.Services;

/// <summary>"Watching now": manual check-ins (recorded as a play when they finish) and live Jellyfin playback.</summary>
public class CheckInService(AppDbContext db, CatalogService catalog, TrackingService tracking, ActivityService activity, LiveHub live)
{
    /// <summary>Jellyfin sessions that never sent a stop are dropped this long after they should have ended.</summary>
    private static readonly TimeSpan StaleGrace = TimeSpan.FromMinutes(30);

    /// <summary>A Jellyfin session that hasn't pinged in this long is over, whatever its runtime says (closed player, paused and walked away).</summary>
    private static readonly TimeSpan QuietLimit = TimeSpan.FromHours(1);

    /// <summary>A Jellyfin player paused for this long is treated as walked away from.</summary>
    public static readonly TimeSpan PauseLimit = TimeSpan.FromMinutes(30);

    public async Task<NowWatchingDto?> GetAsync(Guid userId, CancellationToken ct)
    {
        var c = await db.CheckIns.AsNoTracking().FirstOrDefaultAsync(x => x.UserId == userId, ct);
        return c is null || !IsLive(c) ? null : (await ToDtosAsync([c], ct)).FirstOrDefault();
    }

    public static bool IsLive(CheckIn c) =>
        c.Source == WatchSource.Manual
            ? c.EndsAt > DateTimeOffset.UtcNow
            : c.EndsAt + StaleGrace > DateTimeOffset.UtcNow && c.LastPingAt + QuietLimit > DateTimeOffset.UtcNow
              && (c.PausedAt == null || c.PausedAt + PauseLimit > DateTimeOffset.UtcNow);

    /// <summary>Starts (or replaces) the user's check-in. endsAt defaults to start + runtime. A player passes startedAt
    /// (now minus its playback position) so the progress bar matches where it is, even when resumed partway through.</summary>
    public async Task<NowWatchingDto> StartAsync(Guid userId, CheckInRequest req, WatchSource source, DateTimeOffset? endsAt, CancellationToken ct,
        DateTimeOffset? startedAt = null)
    {
        var runtime = await RuntimeAsync(req, ct);
        var now = DateTimeOffset.UtcNow;
        // Already partway through (checking in by hand): started that long ago, ends that much sooner.
        if (startedAt is null && endsAt is null && req.Minutes is > 0 and var watched)
        {
            var into = Math.Min(watched, Math.Max(0, runtime - 1));
            startedAt = now.AddMinutes(-into);
            endsAt = now.AddMinutes(runtime - into);
        }
        void Apply(CheckIn row)
        {
            var same = row.Type == req.Type && row.TmdbId == req.TmdbId && row.SeasonNumber == req.SeasonNumber && row.EpisodeNumber == req.EpisodeNumber && IsLive(row);
            row.Type = req.Type;
            row.TmdbId = req.TmdbId;
            row.SeasonNumber = req.Type == MediaType.Episode ? req.SeasonNumber : null;
            row.EpisodeNumber = req.Type == MediaType.Episode ? req.EpisodeNumber : null;
            if (startedAt is { } at) row.StartedAt = at;
            else if (!same) row.StartedAt = now;
            row.EndsAt = endsAt ?? now.AddMinutes(runtime);
            row.Source = source;
            row.LastPingAt = now;
            row.PausedAt = null;
        }

        var row = await db.CheckIns.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (row is null && db.Database.IsRelational())
        {
            // Jellyfin sends playback start and the first progress report a few ms apart, and both find no
            // check-in. Creating it with ON CONFLICT DO NOTHING lets the later one update the earlier one's row
            // instead of failing on the key, which EF logs as an error (and that set off the error alert email).
            var at = now.ToUniversalTime();
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO "CheckIns" ("UserId", "Type", "TmdbId", "StartedAt", "EndsAt", "Source", "LastPingAt")
                VALUES ({userId}, {(int)req.Type}, {req.TmdbId}, {at}, {at}, {(int)source}, {at})
                ON CONFLICT ("UserId") DO NOTHING
                """, ct);
            row = await db.CheckIns.FirstAsync(x => x.UserId == userId, ct);
        }
        if (row is null) db.CheckIns.Add(row = new CheckIn { UserId = userId });   // in-memory tests
        Apply(row);
        await db.SaveChangesAsync(ct);
        await live.NotifyWithFollowersAsync(db, userId, ct);
        return (await ToDtosAsync([row], ct))[0];
    }

    /// <summary>How long a check-in to this lasts: the movie's or episode's runtime (a typical length if unknown).</summary>
    public async Task<int> RuntimeAsync(CheckInRequest req, CancellationToken ct)
    {
        int runtime;
        switch (req.Type)
        {
            case MediaType.Movie:
                var movie = await catalog.EnsureMovieAsync(req.TmdbId, ct) ?? throw new TrackingException("Movie not found.");
                runtime = movie.Runtime is > 0 ? movie.Runtime.Value : 120;
                break;
            case MediaType.Episode when req.SeasonNumber is { } s && req.EpisodeNumber is { } e:
                var show = await catalog.EnsureShowAsync(req.TmdbId, ct) ?? throw new TrackingException("Show not found.");
                var ep = await db.Episodes.AsNoTracking().FirstOrDefaultAsync(x => x.ShowTmdbId == req.TmdbId && x.SeasonNumber == s && x.EpisodeNumber == e, ct)
                         ?? throw new TrackingException($"S{s:00}E{e:00} isn't an episode of this show.");
                runtime = ep.Runtime is > 0 ? ep.Runtime.Value : show.EpisodeRuntime is > 0 ? show.EpisodeRuntime.Value : 45;
                break;
            default:
                throw new TrackingException("Check in to a movie or an episode.");
        }
        return runtime;
    }

    /// <summary>Moves your check-in to this many minutes in (it was started earlier or later than you checked in),
    /// keeping its length. Only one you made by hand: a media server reports its own position.</summary>
    public async Task<NowWatchingDto?> MoveAsync(Guid userId, int minutes, CancellationToken ct)
    {
        var row = await db.CheckIns.FirstOrDefaultAsync(x => x.UserId == userId, ct);
        if (row is null || row.Source != WatchSource.Manual || !IsLive(row)) return null;
        var now = DateTimeOffset.UtcNow;
        var length = row.EndsAt - row.StartedAt;
        var into = TimeSpan.FromMinutes(Math.Clamp(minutes, 0, Math.Max(0, (int)length.TotalMinutes - 1)));
        row.StartedAt = now - into;
        row.EndsAt = row.StartedAt + length;
        row.LastPingAt = now;
        await db.SaveChangesAsync(ct);
        await live.NotifyWithFollowersAsync(db, userId, ct);
        return (await ToDtosAsync([row], ct))[0];
    }

    public async Task<bool> CancelAsync(Guid userId, CancellationToken ct, WatchSource? onlySource = null)
    {
        var q = db.CheckIns.Where(x => x.UserId == userId);
        if (onlySource is { } src) q = q.Where(x => x.Source == src);
        if (await q.ExecuteDeleteAsync(ct) == 0) return false;
        await live.NotifyWithFollowersAsync(db, userId, ct);
        return true;
    }

    /// <summary>Records finished manual check-ins as plays and clears abandoned Jellyfin ones.</summary>
    public async Task<int> CompleteDueAsync(CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var due = await db.CheckIns.Where(x => x.Source == WatchSource.Manual && x.EndsAt <= now).ToListAsync(ct);
        foreach (var c in due)
        {
            db.CheckIns.Remove(c);
            await db.SaveChangesAsync(ct);
            try
            {
                await tracking.WatchAsync(c.UserId, new WatchRequest(c.Type, c.TmdbId, c.SeasonNumber, c.EpisodeNumber, c.EndsAt, WatchTime.Custom), WatchSource.Manual, ct);
                await activity.LogAsync(c.UserId, ActivityKind.Watch, c.Type, c.TmdbId, c.SeasonNumber, c.EpisodeNumber, "check-in finished");
            }
            catch (TrackingException) { /* the title vanished from TMDB; nothing to record */ }
            await live.NotifyWithFollowersAsync(db, c.UserId, ct);
        }
        var staleBefore = now - StaleGrace;
        var quietBefore = now - QuietLimit;
        var pausedBefore = now - PauseLimit;
        var stale = db.CheckIns.Where(x => x.Source != WatchSource.Manual && (x.EndsAt < staleBefore || x.LastPingAt < quietBefore || x.PausedAt < pausedBefore));
        var staleUsers = await stale.Select(x => x.UserId).ToListAsync(ct);
        if (staleUsers.Count > 0)
        {
            await stale.ExecuteDeleteAsync(ct);
            foreach (var u in staleUsers) await live.NotifyWithFollowersAsync(db, u, ct);
        }
        return due.Count;
    }

    public async Task<List<NowWatchingDto>> ToDtosAsync(IReadOnlyCollection<CheckIn> rows, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var movieIds = rows.Where(r => r.Type == MediaType.Movie).Select(r => r.TmdbId).Distinct().ToList();
        var showIds = rows.Where(r => r.Type == MediaType.Episode).Select(r => r.TmdbId).Distinct().ToList();
        var movies = await db.Movies.AsNoTracking().Where(m => movieIds.Contains(m.TmdbId)).ToDictionaryAsync(m => m.TmdbId, ct);
        var shows = await db.Shows.AsNoTracking().Where(s => showIds.Contains(s.TmdbId)).ToDictionaryAsync(s => s.TmdbId, ct);
        var eps = (await db.Episodes.AsNoTracking().Where(e => showIds.Contains(e.ShowTmdbId))
                .Select(e => new { e.ShowTmdbId, e.SeasonNumber, e.EpisodeNumber, e.Name, e.StillPath }).ToListAsync(ct))
            .ToDictionary(e => (e.ShowTmdbId, (int?)e.SeasonNumber, (int?)e.EpisodeNumber));

        return rows.Select(r =>
        {
            if (r.Type == MediaType.Movie)
            {
                var m = movies.GetValueOrDefault(r.TmdbId);
                return new NowWatchingDto(r.Type, r.TmdbId, m?.Title ?? $"#{r.TmdbId}", null, null, null, m?.PosterPath, m?.BackdropPath, r.StartedAt, r.EndsAt, r.Source, PausedAt: r.PausedAt);
            }
            var s = shows.GetValueOrDefault(r.TmdbId);
            var ep = eps.GetValueOrDefault((r.TmdbId, r.SeasonNumber, r.EpisodeNumber));
            return new NowWatchingDto(r.Type, r.TmdbId, s?.Name ?? $"#{r.TmdbId}", r.SeasonNumber, r.EpisodeNumber, ep?.Name,
                s?.PosterPath, s?.BackdropPath, r.StartedAt, r.EndsAt, r.Source, PausedAt: r.PausedAt);
        }).ToList();
    }
}
