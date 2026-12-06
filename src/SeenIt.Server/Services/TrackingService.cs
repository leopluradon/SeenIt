using System.Globalization;
using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;

namespace SeenIt.Server.Services;

public class TrackingException(string message) : Exception(message);

public class TrackingService(AppDbContext db, CatalogService catalog)
{
    // ---------- Watching ----------

    /// <summary>Records one play. Shows/seasons expand to every aired, unwatched episode.</summary>
    public async Task<int> WatchAsync(Guid userId, WatchRequest req, WatchSource source, CancellationToken ct)
    {
        var when = Resolve(req.When, req.WatchedAt);
        switch (req.Type)
        {
            case MediaType.Movie:
                if (await catalog.EnsureMovieAsync(req.TmdbId, ct) is not { } movie) throw new TrackingException("Movie not found.");
                var at = PlayTime(when, req.WatchedAt, movie.ReleaseDate);
                db.WatchEvents.Add(new WatchEvent { UserId = userId, Type = MediaType.Movie, TmdbId = req.TmdbId, WatchedAt = at, Source = source });
                await DropFromWatchlistAsync(userId, MediaType.Movie, req.TmdbId, ct);
                await db.SaveChangesAsync(ct);
                return 1;

            case MediaType.Episode when req.SeasonNumber is { } s && req.EpisodeNumber is { } e:
                if (await catalog.EnsureShowAsync(req.TmdbId, ct) is null) throw new TrackingException("Show not found.");
                var ep = await db.Episodes.FirstOrDefaultAsync(x => x.ShowTmdbId == req.TmdbId && x.SeasonNumber == s && x.EpisodeNumber == e, ct)
                         ?? throw new TrackingException($"S{s:00}E{e:00} isn't an episode of this show.");
                var played = PlayTime(when, req.WatchedAt, ep.AirDate);
                db.WatchEvents.Add(new WatchEvent
                {
                    UserId = userId, Type = MediaType.Episode, TmdbId = req.TmdbId, SeasonNumber = s, EpisodeNumber = e,
                    WatchedAt = played, Source = source,
                });
                await DropFromWatchlistAsync(userId, MediaType.Show, req.TmdbId, ct);
                if (source == WatchSource.Manual || WatchSources.IsScrobbler(source)) await ResumeOnWatchAsync(userId, req.TmdbId, played, ct);
                await db.SaveChangesAsync(ct);
                await CompleteRewatchIfDoneAsync(userId, req.TmdbId, ct);
                return 1;

            case MediaType.Show:
                return await BulkWatchAsync(userId, new BulkWatchRequest(req.TmdbId, req.SeasonNumber, req.WatchedAt, When: req.When), ct);

            default:
                throw new TrackingException("Episodes need a season and episode number.");
        }
    }

    public async Task<int> BulkWatchAsync(Guid userId, BulkWatchRequest req, CancellationToken ct)
    {
        if (await catalog.EnsureShowAsync(req.ShowTmdbId, ct) is null) throw new TrackingException("Show not found.");
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var when = Resolve(req.When, req.WatchedAt);

        var episodes = await db.Episodes
            .Where(e => e.ShowTmdbId == req.ShowTmdbId && e.AirDate != null && e.AirDate <= today)
            .Where(e => req.SeasonNumber == null ? e.SeasonNumber > 0 : e.SeasonNumber == req.SeasonNumber)
            .OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber) // recorded in this order, which breaks History's ties
            .Select(e => new { e.SeasonNumber, e.EpisodeNumber, e.AirDate })
            .ToListAsync(ct);

        // During a rewatch, "unwatched" means not played again yet.
        var since = await ActiveRewatchStartAsync(userId, req.ShowTmdbId, ct) ?? DateTimeOffset.MinValue;
        var watched = req.OnlyUnwatched
            ? (await db.WatchEvents
                .Where(w => w.UserId == userId && w.Type == MediaType.Episode && w.TmdbId == req.ShowTmdbId && w.WatchedAt >= since)
                .Select(w => new { S = w.SeasonNumber!.Value, E = w.EpisodeNumber!.Value }).ToListAsync(ct))
                .Select(w => (w.S, w.E)).ToHashSet()
            : [];

        // Following another watch order (chronological, ...): record them in that order instead.
        // Episodes it leaves out go after, in season order.
        if ((await WatchOrderService.SequencesAsync(db, userId, [req.ShowTmdbId], ct)).GetValueOrDefault(req.ShowTmdbId).Sequence is { Count: > 0 } sequence)
        {
            var position = sequence.Select((x, i) => (x, i)).GroupBy(t => t.x).ToDictionary(g => g.Key, g => g.First().i);
            episodes = episodes.OrderBy(e => position.TryGetValue((e.SeasonNumber, e.EpisodeNumber), out var i) ? i : int.MaxValue)
                .ThenBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ToList();
        }

        var added = 0;
        var stamp = DateTimeOffset.UtcNow;
        var latest = DateTimeOffset.MinValue;
        foreach (var e in episodes.Where(e => !watched.Contains((e.SeasonNumber, e.EpisodeNumber))))
        {
            var played = PlayTime(when, req.WatchedAt, e.AirDate);
            if (played > latest) latest = played;
            db.WatchEvents.Add(new WatchEvent
            {
                UserId = userId, Type = MediaType.Episode, TmdbId = req.ShowTmdbId,
                SeasonNumber = e.SeasonNumber, EpisodeNumber = e.EpisodeNumber,
                // "Release date" gives every episode its own air date.
                WatchedAt = played, Source = WatchSource.Manual,
                // Plays sharing one time sort by when they were recorded: make that the order above, explicitly.
                CreatedAt = stamp.AddTicks(added * 10),
            });
            added++;
        }
        if (added > 0)
        {
            await DropFromWatchlistAsync(userId, MediaType.Show, req.ShowTmdbId, ct);
            await ResumeOnWatchAsync(userId, req.ShowTmdbId, latest, ct);
        }
        await db.SaveChangesAsync(ct);
        if (added > 0) await CompleteRewatchIfDoneAsync(userId, req.ShowTmdbId, ct);
        return added;
    }

    /// <summary>
    /// Watching a paused or dropped show picks it back up, when the viewing is after you paused or dropped it.
    /// Logging old viewings (catching up your history, "date unknown", release dates) leaves the status alone.
    /// The change is saved with the caller's SaveChanges.
    /// </summary>
    public async Task ResumeOnWatchAsync(Guid userId, int showId, DateTimeOffset watchedAt, CancellationToken ct)
    {
        if (await db.ShowStates.FirstOrDefaultAsync(x => x.UserId == userId && x.ShowTmdbId == showId
                && (x.Status == ShowTrackStatus.Paused || x.Status == ShowTrackStatus.Dropped), ct) is { } state
            && !WatchDates.IsUnknown(watchedAt) && watchedAt > state.UpdatedAt)
            db.ShowStates.Remove(state);
    }

    // ---------- Rewatches ----------

    private Task<DateTimeOffset?> ActiveRewatchStartAsync(Guid userId, int showId, CancellationToken ct) =>
        db.Rewatches.Where(r => r.UserId == userId && r.ShowTmdbId == showId && r.CompletedAt == null)
            .Select(r => (DateTimeOffset?)r.StartedAt).FirstOrDefaultAsync(ct);

    /// <summary>Starts going through a show again; progress and Up Next restart from the first episode.</summary>
    public async Task<int> StartRewatchAsync(Guid userId, int showId, CancellationToken ct)
    {
        if (await ActiveRewatchStartAsync(userId, showId, ct) is not null) throw new TrackingException("You're already rewatching this show.");
        if (!await db.WatchEvents.AnyAsync(w => w.UserId == userId && w.Type == MediaType.Episode && w.TmdbId == showId && w.SeasonNumber > 0, ct))
            throw new TrackingException("Watch the show before starting a rewatch.");
        var number = await db.Rewatches.CountAsync(r => r.UserId == userId && r.ShowTmdbId == showId, ct) + 2;
        db.Rewatches.Add(new ShowRewatch { UserId = userId, ShowTmdbId = showId, Number = number, StartedAt = DateTimeOffset.UtcNow });
        // A rewatch is something you're watching, so un-pause/un-drop it.
        await db.ShowStates.Where(x => x.UserId == userId && x.ShowTmdbId == showId).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        return number;
    }

    /// <summary>Abandons the rewatch in progress. Its plays stay in your history.</summary>
    public async Task<bool> StopRewatchAsync(Guid userId, int showId, CancellationToken ct) =>
        await db.Rewatches.Where(r => r.UserId == userId && r.ShowTmdbId == showId && r.CompletedAt == null).ExecuteDeleteAsync(ct) > 0;

    /// <summary>Marks the rewatch finished once every aired regular episode has been played since it started.</summary>
    public async Task CompleteRewatchIfDoneAsync(Guid userId, int showId, CancellationToken ct)
    {
        var rewatch = await db.Rewatches.FirstOrDefaultAsync(r => r.UserId == userId && r.ShowTmdbId == showId && r.CompletedAt == null, ct);
        if (rewatch is null) return;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var aired = await db.Episodes.CountAsync(e => e.ShowTmdbId == showId && e.SeasonNumber > 0 && e.AirDate != null && e.AirDate <= today, ct);
        var seen = await db.WatchEvents
            .Where(w => w.UserId == userId && w.Type == MediaType.Episode && w.TmdbId == showId && w.SeasonNumber > 0 && w.WatchedAt >= rewatch.StartedAt)
            .Join(db.Episodes.Where(e => e.ShowTmdbId == showId && e.AirDate != null && e.AirDate <= today),
                w => new { S = w.SeasonNumber!.Value, E = w.EpisodeNumber!.Value }, e => new { S = e.SeasonNumber, E = e.EpisodeNumber }, (w, e) => e)
            .Select(e => new { e.SeasonNumber, e.EpisodeNumber }).Distinct().CountAsync(ct);
        if (aired == 0 || seen < aired) return;
        rewatch.CompletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Deletes one play; returns it as it was (for undo), or null if it isn't yours.</summary>
    public async Task<RestorePlay?> DeleteHistoryAsync(Guid userId, Guid id, CancellationToken ct)
    {
        var q = db.WatchEvents.Where(w => w.UserId == userId && w.Id == id);
        var play = await q.Select(w => new RestorePlay(w.Type, w.TmdbId, w.SeasonNumber, w.EpisodeNumber, w.WatchedAt, w.Source)).FirstOrDefaultAsync(ct);
        return play is not null && await q.ExecuteDeleteAsync(ct) > 0 ? play : null;
    }

    /// <summary>Moves one play to another date. Returns (before, after), or null if it isn't yours.</summary>
    public async Task<(DateTimeOffset Before, PlayDto After)?> EditPlayAsync(Guid userId, Guid id, EditPlayRequest req, CancellationToken ct)
    {
        var play = await db.WatchEvents.FirstOrDefaultAsync(w => w.UserId == userId && w.Id == id, ct);
        if (play is null) return null;
        DateOnly? released = null;
        if (req.When == WatchTime.ReleaseDate)
            released = play.Type == MediaType.Movie
                ? await db.Movies.Where(m => m.TmdbId == play.TmdbId).Select(m => m.ReleaseDate).FirstOrDefaultAsync(ct)
                : await db.Episodes.Where(e => e.ShowTmdbId == play.TmdbId && e.SeasonNumber == play.SeasonNumber && e.EpisodeNumber == play.EpisodeNumber)
                    .Select(e => e.AirDate).FirstOrDefaultAsync(ct);
        if (req.When == WatchTime.ReleaseDate && released is null) throw new TrackingException("There's no release date to use.");
        var before = play.WatchedAt;
        play.WatchedAt = PlayTime(req.When, req.WatchedAt, released);
        await db.SaveChangesAsync(ct);
        return (before, new PlayDto(play.Id, play.WatchedAt, play.Source));
    }

    /// <summary>
    /// Re-dates several plays. A custom date applies to all of them, keeping their order a minute
    /// apart (a binge stays in sequence); "release date" uses each one's own. Returns the old dates, for undo.
    /// </summary>
    public async Task<List<PlayDate>> EditPlaysAsync(Guid userId, BulkEditPlaysRequest req, CancellationToken ct)
    {
        if (req.Ids.Count > 2000) throw new TrackingException("That's too many plays at once.");
        if (req.When == WatchTime.Custom && req.WatchedAt is null) throw new TrackingException("Pick a date.");
        var plays = await db.WatchEvents.Where(w => w.UserId == userId && req.Ids.Contains(w.Id))
            .OrderBy(w => w.WatchedAt).ThenBy(w => w.CreatedAt).ToListAsync(ct);
        var before = plays.Select(p => new PlayDate(p.Id, p.WatchedAt)).ToList();

        Dictionary<int, DateOnly?> movieDates = [];
        Dictionary<(int, int?, int?), DateOnly?> episodeDates = [];
        if (req.When == WatchTime.ReleaseDate)
        {
            var movieIds = plays.Where(p => p.Type == MediaType.Movie).Select(p => p.TmdbId).Distinct().ToList();
            var showIds = plays.Where(p => p.Type == MediaType.Episode).Select(p => p.TmdbId).Distinct().ToList();
            movieDates = await db.Movies.Where(m => movieIds.Contains(m.TmdbId)).Select(m => new { m.TmdbId, m.ReleaseDate })
                .ToDictionaryAsync(m => m.TmdbId, m => m.ReleaseDate, ct);
            episodeDates = (await db.Episodes.Where(e => showIds.Contains(e.ShowTmdbId))
                    .Select(e => new { e.ShowTmdbId, e.SeasonNumber, e.EpisodeNumber, e.AirDate }).ToListAsync(ct))
                .ToDictionary(e => (e.ShowTmdbId, (int?)e.SeasonNumber, (int?)e.EpisodeNumber), e => e.AirDate);
        }

        for (var i = 0; i < plays.Count; i++)
        {
            var p = plays[i];
            p.WatchedAt = req.When switch
            {
                WatchTime.Custom => req.WatchedAt!.Value.ToUniversalTime().AddMinutes(i),
                WatchTime.ReleaseDate => PlayTime(WatchTime.ReleaseDate, null,
                    p.Type == MediaType.Movie ? movieDates.GetValueOrDefault(p.TmdbId) : episodeDates.GetValueOrDefault((p.TmdbId, p.SeasonNumber, p.EpisodeNumber))),
                _ => PlayTime(req.When, req.WatchedAt, null),
            };
        }
        await db.SaveChangesAsync(ct);
        return before;
    }

    /// <summary>Puts plays back on the dates given (undo for <see cref="EditPlaysAsync"/>).</summary>
    public async Task<int> SetPlayDatesAsync(Guid userId, IReadOnlyList<PlayDate> dates, CancellationToken ct)
    {
        if (dates.Count > 2000) throw new TrackingException("That's too many plays at once.");
        var byId = dates.ToDictionary(d => d.Id, d => d.WatchedAt.ToUniversalTime());
        var ids = byId.Keys.ToList();
        var plays = await db.WatchEvents.Where(w => w.UserId == userId && ids.Contains(w.Id)).ToListAsync(ct);
        foreach (var p in plays) p.WatchedAt = byId[p.Id];
        await db.SaveChangesAsync(ct);
        return plays.Count;
    }

    /// <summary>Deletes several plays at once; returns them as they were (for undo).</summary>
    public async Task<List<RestorePlay>> DeleteHistoryAsync(Guid userId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        if (ids.Count > 5000) throw new TrackingException("That's too many plays at once.");
        var q = db.WatchEvents.Where(w => w.UserId == userId && ids.Contains(w.Id));
        // Oldest first, so an undo records them back in the same order (ties break on when a play was recorded).
        var plays = await q.OldestFirst().Select(w => new RestorePlay(w.Type, w.TmdbId, w.SeasonNumber, w.EpisodeNumber, w.WatchedAt, w.Source)).ToListAsync(ct);
        await q.ExecuteDeleteAsync(ct);
        return plays;
    }

    /// <summary>Removes every play of a movie, a whole show, a season or a single episode; returns them (for undo).</summary>
    public async Task<List<RestorePlay>> UnwatchAsync(Guid userId, MediaType type, int tmdbId, int? season, int? episode, CancellationToken ct)
    {
        var q = db.WatchEvents.Where(w => w.UserId == userId && w.TmdbId == tmdbId);
        q = type == MediaType.Movie ? q.Where(w => w.Type == MediaType.Movie) : q.Where(w => w.Type == MediaType.Episode);
        if (type != MediaType.Movie && season is not null) q = q.Where(w => w.SeasonNumber == season);
        if (type != MediaType.Movie && episode is not null) q = q.Where(w => w.EpisodeNumber == episode);
        // Oldest first, so an undo records them back in the same order (ties break on when a play was recorded).
        var plays = await q.OldestFirst().Select(w => new RestorePlay(w.Type, w.TmdbId, w.SeasonNumber, w.EpisodeNumber, w.WatchedAt, w.Source)).ToListAsync(ct);
        await q.ExecuteDeleteAsync(ct);
        return plays;
    }

    /// <summary>Puts deleted plays back exactly as they were (undo).</summary>
    public async Task<int> RestoreAsync(Guid userId, IReadOnlyList<RestorePlay> plays, CancellationToken ct)
    {
        if (plays.Count > 5000) throw new TrackingException("That's too many plays to restore at once.");
        var stamp = DateTimeOffset.UtcNow;
        var n = 0;
        foreach (var p in plays)
        {
            if (p.Type is not (MediaType.Movie or MediaType.Episode) || (p.Type == MediaType.Episode && (p.SeasonNumber is null || p.EpisodeNumber is null)))
                throw new TrackingException("That play can't be restored.");
            db.WatchEvents.Add(new WatchEvent
            {
                UserId = userId, Type = p.Type, TmdbId = p.TmdbId,
                SeasonNumber = p.Type == MediaType.Episode ? p.SeasonNumber : null,
                EpisodeNumber = p.Type == MediaType.Episode ? p.EpisodeNumber : null,
                WatchedAt = p.WatchedAt, Source = p.Source,
                CreatedAt = stamp.AddTicks(10 * n++),   // the order given (oldest first) breaks ties the same way again
            });
        }
        await db.SaveChangesAsync(ct);
        return plays.Count;
    }

    /// <summary>
    /// Moves your plays, ratings, watchlist and list entries from one TMDB title to another, for an
    /// import or Jellyfin match that picked the wrong one. Where the right title already has a
    /// rating, watchlist entry or list entry, that one is kept and the wrong title's is dropped.
    /// For shows, episode plays keep their season/episode numbers.
    /// </summary>
    public async Task<RematchResult> RematchAsync(Guid userId, MediaType type, int from, int to, CancellationToken ct)
    {
        if (type is not (MediaType.Movie or MediaType.Show)) throw new TrackingException("Only movies and shows can be re-matched.");
        if (from == to) throw new TrackingException("That's the same title.");
        await EnsureMetaAsync(type, to, ct);
        var movie = type == MediaType.Movie;

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var plays = await db.WatchEvents.Where(w => w.UserId == userId && w.TmdbId == from && (movie ? w.Type == MediaType.Movie : w.Type == MediaType.Episode))
            .ExecuteUpdateAsync(s => s.SetProperty(w => w.TmdbId, to), ct);
        await db.CheckIns.Where(c => c.UserId == userId && c.TmdbId == from && (movie ? c.Type == MediaType.Movie : c.Type != MediaType.Movie))
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.TmdbId, to), ct);

        // Ratings: movie, or show/season/episode ratings of the show.
        var ratingsQ = db.Ratings.Where(r => r.UserId == userId && r.TmdbId == from && (movie ? r.Type == MediaType.Movie : r.Type != MediaType.Movie));
        await ratingsQ.Where(r => db.Ratings.Any(t => t.UserId == userId && t.TmdbId == to && t.Type == r.Type
                                                     && t.SeasonNumber == r.SeasonNumber && t.EpisodeNumber == r.EpisodeNumber))
            .ExecuteDeleteAsync(ct);
        var ratings = await ratingsQ.ExecuteUpdateAsync(s => s.SetProperty(r => r.TmdbId, to), ct);

        var watchQ = db.Watchlist.Where(w => w.UserId == userId && w.Type == type && w.TmdbId == from);
        if (await db.Watchlist.AnyAsync(w => w.UserId == userId && w.Type == type && w.TmdbId == to, ct)) await watchQ.ExecuteDeleteAsync(ct);
        var watchlist = await watchQ.ExecuteUpdateAsync(s => s.SetProperty(w => w.TmdbId, to), ct);

        var favQ = db.Favorites.Where(f => f.UserId == userId && f.Type == type && f.TmdbId == from);
        if (await db.Favorites.AnyAsync(f => f.UserId == userId && f.Type == type && f.TmdbId == to, ct)) await favQ.ExecuteDeleteAsync(ct);
        await favQ.ExecuteUpdateAsync(s => s.SetProperty(f => f.TmdbId, to), ct);

        var itemsQ = db.ListItems.Where(i => i.Type == type && i.TmdbId == from && db.Lists.Any(l => l.Id == i.ListId && l.UserId == userId));
        await itemsQ.Where(i => db.ListItems.Any(t => t.ListId == i.ListId && t.Type == type && t.TmdbId == to)).ExecuteDeleteAsync(ct);
        var listEntries = await itemsQ.ExecuteUpdateAsync(s => s.SetProperty(i => i.TmdbId, to), ct);

        await MoveLibraryAsync(db, userId, type, from, to, ct);

        if (!movie)
        {
            var stateQ = db.ShowStates.Where(s => s.UserId == userId && s.ShowTmdbId == from);
            if (await db.ShowStates.AnyAsync(s => s.UserId == userId && s.ShowTmdbId == to, ct)) await stateQ.ExecuteDeleteAsync(ct);
            await stateQ.ExecuteUpdateAsync(s => s.SetProperty(x => x.ShowTmdbId, to), ct);
            await db.Rewatches.Where(r => r.UserId == userId && r.ShowTmdbId == from).ExecuteUpdateAsync(s => s.SetProperty(r => r.ShowTmdbId, to), ct);
        }
        await tx.CommitAsync(ct);
        return new RematchResult(plays, ratings, watchlist, listEntries);
    }

    /// <summary>Plays of the same movie/episode within a day of the one before: probably logged twice.</summary>
    public async Task<List<DuplicateGroup>> DuplicatesAsync(Guid userId, CancellationToken ct)
    {
        var plays = await db.WatchEvents.Where(w => w.UserId == userId && w.WatchedAt > WatchDates.Unknown)
            .Select(w => new { w.Id, w.Type, w.TmdbId, w.SeasonNumber, w.EpisodeNumber, w.WatchedAt, w.Source }).ToListAsync(ct);
        var groups = new List<(MediaType Type, int TmdbId, int? Season, int? Episode, List<DuplicatePlay> Plays)>();
        foreach (var item in plays.GroupBy(p => (p.Type, p.TmdbId, p.SeasonNumber, p.EpisodeNumber)).Where(g => g.Count() > 1))
        {
            List<DuplicatePlay>? run = null;
            DuplicatePlay? previous = null;
            foreach (var p in item.OrderBy(p => p.WatchedAt))
            {
                var play = new DuplicatePlay(p.Id, p.WatchedAt, p.Source);
                if (previous is not null && play.WatchedAt - previous.WatchedAt <= TimeSpan.FromDays(1))
                {
                    if (run is null)
                    {
                        run = [previous];
                        groups.Add((item.Key.Type, item.Key.TmdbId, item.Key.SeasonNumber, item.Key.EpisodeNumber, run));
                    }
                    run.Add(play);
                }
                else run = null;
                previous = play;
            }
        }

        var (movies, shows) = await LoadMetaAsync(groups.Select(g => (g.Type == MediaType.Movie ? MediaType.Movie : MediaType.Show, g.TmdbId)), ct);
        return groups
            .OrderByDescending(g => g.Plays.Max(p => p.WatchedAt))
            .Take(500)
            .Select(g => g.Type == MediaType.Movie
                ? new DuplicateGroup(g.Type, g.TmdbId, null, null, movies.GetValueOrDefault(g.TmdbId)?.Title ?? $"Movie {g.TmdbId}", movies.GetValueOrDefault(g.TmdbId)?.PosterPath, g.Plays)
                : new DuplicateGroup(g.Type, g.TmdbId, g.Season, g.Episode, shows.GetValueOrDefault(g.TmdbId)?.Name ?? $"Show {g.TmdbId}", shows.GetValueOrDefault(g.TmdbId)?.PosterPath, g.Plays))
            .ToList();
    }

    /// <summary>The user's saved time zone if they have one, otherwise the one the device sent.</summary>
    public async Task<string?> ZoneIdAsync(Guid userId, string? deviceZone, CancellationToken ct) =>
        await db.Users.Where(u => u.Id == userId).Select(u => u.TimeZone).FirstOrDefaultAsync(ct) ?? deviceZone;

    private static WatchTime Resolve(WatchTime? when, DateTimeOffset? at) =>
        when ?? (at is null ? WatchTime.Now : WatchTime.Custom);

    /// <summary>Turns a watch-time choice into the timestamp stored for one play.</summary>
    public static DateTimeOffset PlayTime(WatchTime when, DateTimeOffset? at, DateOnly? released) => when switch
    {
        WatchTime.Unknown => WatchDates.Unknown,
        // Noon UTC keeps the calendar day the same in every time zone. Unreleased → now.
        WatchTime.ReleaseDate when released is { } d && d <= DateOnly.FromDateTime(DateTime.UtcNow)
            => new DateTimeOffset(d.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero),
        WatchTime.Custom => Clamp(at),
        _ => DateTimeOffset.UtcNow,
    };

    private static DateTimeOffset Clamp(DateTimeOffset? at)
    {
        // Future dates are allowed (logging a planned viewing ahead); only nonsense is replaced.
        var now = DateTimeOffset.UtcNow;
        if (at is null || at > now.AddYears(5)) return now;
        return at.Value < new DateTimeOffset(1900, 1, 1, 0, 0, 0, TimeSpan.Zero) ? now : at.Value.ToUniversalTime();
    }

    // ---------- History ----------

    public Task<HistoryPage> GetHistoryAsync(Guid userId, HistoryQuery f, CancellationToken ct) => GetHistoryAsync([userId], f, null, ct);

    /// <summary>
    /// History across several people (friends' history). With names, each row says whose play it is,
    /// and the Shows view groups per person as well as per show and day.
    /// </summary>
    public async Task<HistoryPage> GetHistoryAsync(IReadOnlyCollection<Guid> userIds, HistoryQuery f, IReadOnlyDictionary<Guid, string>? names, CancellationToken ct)
    {
        var page = await GetHistoryCoreAsync(userIds, f, names, ct);
        // Premiere/finale badges on single episodes (not on a show's day of several).
        var marker = await EpisodeMarker.LoadAsync(db, page.Items.Where(i => i.Type == MediaType.Episode).Select(i => i.TmdbId), ct);
        return page with { Items = page.Items.Select(i => i.Episodes is null or 1 ? marker.Mark(i) : i).ToList() };
    }

    /// <summary>
    /// Every play matching the filters (newest first, at most 5,000): what a history share image is drawn from. The Shows view's filter means episodes here.
    /// </summary>
    public async Task<List<HistoryEntry>> HistoryPlaysAsync(Guid userId, HistoryQuery f, CancellationToken ct)
    {
        if (f.Type == MediaType.Show) f = f with { Type = MediaType.Episode };
        var q = FilterHistory(db.WatchEvents.Where(w => w.UserId == userId), f);
        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            var ids = await SearchPlaysAsync([userId], f.Q, ct);
            q = q.Where(w => ids.Contains(w.Id));
        }
        return await ToHistoryAsync(await q.NewestFirst().Take(5000).ToListAsync(ct), ct);
    }

    private async Task<HistoryPage> GetHistoryCoreAsync(IReadOnlyCollection<Guid> userIds, HistoryQuery f, IReadOnlyDictionary<Guid, string>? names, CancellationToken ct)
    {
        // One per show can list everything on one page (a few hundred rows); plays stay at 100 a page.
        var pageSize = Math.Clamp(f.PageSize, 1, f.PerShow && f.Type == MediaType.Show ? 5000 : 100);
        var page = Math.Max(f.Page, 1);
        var people = userIds.ToList();
        var q = FilterHistory(people.Count == 1 ? db.WatchEvents.Where(w => w.UserId == people[0]) : db.WatchEvents.Where(w => people.Contains(w.UserId)), f);
        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            // Find the matching plays once. As a filter inside every query below (count, page,
            // totals, day sums) the title/episode-name search ran over every episode again each time.
            var ids = await SearchPlaysAsync(people, f.Q, ct);
            q = q.Where(w => ids.Contains(w.Id));
        }

        if (f.Type == MediaType.Show) return await ShowHistoryAsync(q, f, page, pageSize, names, ct);

        var total = await q.CountAsync(ct);
        var ordered = f.Oldest
            ? q.OldestFirst()
            : q.NewestFirst();
        var rows = await ordered.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        var minutes = total > 0 ? await MinutesAsync(q, ct) : 0;
        var entries = await ToHistoryAsync(rows, ct);
        if (names is not null) entries = rows.Zip(entries, (r, e) => e with { Who = names.GetValueOrDefault(r.UserId) }).ToList();
        return new(entries, page, (total + pageSize - 1) / pageSize, total, minutes, await DayTotalsAsync(q, entries, f.TimeZone, ct, f.Unit));
    }

    /// <summary>
    /// The Shows view: one row per show per day, month or year (HistoryQuery.Unit; unknown dates count as one), newest first,
    /// with how many episodes and which. Paged by rows, so a day's group is never split.
    /// </summary>
    private async Task<HistoryPage> ShowHistoryAsync(IQueryable<WatchEvent> q, HistoryQuery f, int page, int pageSize, IReadOnlyDictionary<Guid, string>? names, CancellationToken ct)
    {
        var tz = ReviewService.Zone(f.TimeZone);
        var plays = await q.Select(w => new { w.Id, w.UserId, w.TmdbId, S = w.SeasonNumber ?? 0, E = w.EpisodeNumber ?? 0, w.WatchedAt, w.CreatedAt }).ToListAsync(ct);
        var groups = plays
            .GroupBy(p => (Day: f.PerShow || WatchDates.IsUnknown(p.WatchedAt) ? (DateOnly?)null : Bucket(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(p.WatchedAt, tz).DateTime), f.Unit), p.TmdbId, p.UserId))
            .Select(g => (Key: g.Key, Plays: g.OrderBy(p => p.WatchedAt).ThenBy(p => p.CreatedAt).ToList()))
            .ToList();
        if (f.PerShow) return await PerShowHistoryAsync(groups.Select(g => (g.Key.TmdbId, g.Key.UserId, g.Plays.Select(p => (p.Id, p.S, p.E, p.WatchedAt, p.CreatedAt)).ToList())).ToList(),
            q, f, page, pageSize, names, ct);
        // Newest first; "date unknown" goes last (first when oldest-first), like the plain view.
        groups = (f.Oldest
                ? groups.OrderBy(g => g.Plays[0].WatchedAt).ThenBy(g => g.Plays[0].CreatedAt)
                : groups.OrderByDescending(g => g.Plays[^1].WatchedAt).ThenByDescending(g => g.Plays[^1].CreatedAt))
            .ToList();
        var total = groups.Count;
        var pageGroups = groups.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        // Titles and runtimes for the plays on this page.
        var ids = pageGroups.SelectMany(g => g.Plays.Select(p => p.Id)).ToHashSet();
        var detailed = (await ToHistoryAsync(await db.WatchEvents.AsNoTracking().Where(w => ids.Contains(w.Id)).ToListAsync(ct), ct)).ToDictionary(e => e.Id);
        var entries = pageGroups.Select(g =>
        {
            var latest = detailed[(f.Oldest ? g.Plays[0] : g.Plays[^1]).Id];
            var eps = g.Plays.Select(p => (p.S, p.E)).Distinct().Order().ToList();
            string Code((int S, int E) x) => x.S == 0 ? $"Special {x.E}" : $"S{x.S:00}E{x.E:00}";
            var range = eps.Count == 1 ? Code(eps[0]) : $"{Code(eps[0])}–{Code(eps[^1])}";
            var runtime = g.Plays.Sum(p => detailed[p.Id].Runtime ?? 0);
            return latest with { Type = MediaType.Show, SeasonNumber = null, EpisodeNumber = null, EpisodeTitle = null,
                Runtime = runtime > 0 ? runtime : null, Episodes = g.Plays.Count, Range = range, Who = names?.GetValueOrDefault(g.Key.UserId) };
        }).ToList();

        var minutes = total > 0 ? await MinutesAsync(q, ct) : 0;
        return new(entries, page, (total + pageSize - 1) / pageSize, total, minutes, await DayTotalsAsync(q, entries, f.TimeZone, ct, f.Unit));
    }

    /// <summary>
    /// One row per show (per person on friends' history) over everything matched: how many of its aired
    /// episodes were seen, which seasons, and when it was last watched (first watched when oldest-first).
    /// Plays with no date only decide the order when a show has nothing dated.
    /// </summary>
    private async Task<HistoryPage> PerShowHistoryAsync(List<(int TmdbId, Guid UserId, List<(Guid Id, int S, int E, DateTimeOffset At, DateTimeOffset Created)> Plays)> groups,
        IQueryable<WatchEvent> q, HistoryQuery f, int page, int pageSize, IReadOnlyDictionary<Guid, string>? names, CancellationToken ct)
    {
        var showIds = groups.Select(g => g.TmdbId).Distinct().ToList();
        var titles = await db.Shows.AsNoTracking().Where(s => showIds.Contains(s.TmdbId)).Select(s => new { s.TmdbId, s.Name }).ToDictionaryAsync(s => s.TmdbId, s => s.Name, ct);
        DateTimeOffset Pick(List<(Guid Id, int S, int E, DateTimeOffset At, DateTimeOffset Created)> ps, bool first)
        {
            var dated = ps.Where(p => !WatchDates.IsUnknown(p.At)).ToList();
            return dated.Count == 0 ? WatchDates.Unknown : first ? dated[0].At : dated[^1].At;
        }
        var ranked = groups.Select(g => (G: g, At: Pick(g.Plays, f.Oldest), Seen: g.Plays.Select(p => (p.S, p.E)).Distinct().Count(),
            Title: titles.GetValueOrDefault(g.TmdbId) ?? "")).ToList();
        // Nothing dated sorts last whichever way round.
        ranked = (f.ShowSort switch
        {
            "title" => ranked.OrderBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
            "episodes" => ranked.OrderByDescending(r => r.Seen).ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase),
            _ when f.Oldest => ranked.OrderBy(r => WatchDates.IsUnknown(r.At)).ThenBy(r => r.At),
            _ => ranked.OrderBy(r => WatchDates.IsUnknown(r.At)).ThenByDescending(r => r.At),
        }).ToList();
        var total = ranked.Count;
        var pageRows = ranked.Skip((page - 1) * pageSize).Take(pageSize).ToList();

        var pageShows = pageRows.Select(r => r.G.TmdbId).Distinct().ToList();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var aired = await db.Episodes.Where(e => pageShows.Contains(e.ShowTmdbId) && e.SeasonNumber > 0 && e.AirDate != null && e.AirDate <= today)
            .GroupBy(e => e.ShowTmdbId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        // One play per row to borrow the title and poster from: the one at the row's date.
        var reps = pageRows.Select(r => r.G.Plays.FirstOrDefault(p => p.At == r.At).Id is var id && id != Guid.Empty ? id : r.G.Plays[^1].Id).ToList();
        var detailed = (await ToHistoryAsync(await db.WatchEvents.AsNoTracking().Where(w => reps.Contains(w.Id)).ToListAsync(ct), ct)).ToDictionary(e => e.Id);
        var allIds = pageRows.SelectMany(r => r.G.Plays.Select(p => p.Id)).ToHashSet();
        var runtimes = (await ToHistoryAsync(await db.WatchEvents.AsNoTracking().Where(w => allIds.Contains(w.Id)).ToListAsync(ct), ct)).ToDictionary(e => e.Id, e => e.Runtime ?? 0);

        var entries = pageRows.Select((r, i) =>
        {
            var seasons = r.G.Plays.Where(p => p.S > 0).Select(p => p.S).Distinct().Order().ToList();
            var range = seasons.Count switch
            {
                0 => "Specials",
                1 => $"Season {seasons[0]}",
                _ when seasons[^1] - seasons[0] + 1 == seasons.Count => $"Seasons {seasons[0]}–{seasons[^1]}",
                _ => "Seasons " + string.Join(", ", seasons),
            };
            var seenAired = r.G.Plays.Where(p => p.S > 0).Select(p => (p.S, p.E)).Distinct().Count();
            var minutes = r.G.Plays.Sum(p => runtimes.GetValueOrDefault(p.Id));
            return detailed[reps[i]] with { Type = MediaType.Show, SeasonNumber = null, EpisodeNumber = null, EpisodeTitle = null, WatchedAt = r.At,
                Runtime = minutes > 0 ? minutes : null, Episodes = r.Seen, Range = range, Who = names?.GetValueOrDefault(r.G.UserId),
                EpisodesAired = aired.TryGetValue(r.G.TmdbId, out var n) && n >= seenAired ? n : null, YouWatched = null };
        }).ToList();

        var totalMinutes = total > 0 ? await MinutesAsync(q, ct) : 0;
        return new(entries, page, (total + pageSize - 1) / pageSize, total, totalMinutes);
    }

    /// <summary>Total running time of everything matched, not just this page.</summary>
    private async Task<long> MinutesAsync(IQueryable<WatchEvent> q, CancellationToken ct)
    {
        var minutes = 0L;
        {
            var movieMinutes = await q.Where(w => w.Type == MediaType.Movie)
                .Join(db.Movies, w => w.TmdbId, m => m.TmdbId, (w, m) => (long?)m.Runtime).SumAsync(ct) ?? 0;
            var episodeMinutes = await q.Where(w => w.Type == MediaType.Episode)
                .Join(db.Shows, w => w.TmdbId, s => s.TmdbId, (w, s) => new { w.TmdbId, w.SeasonNumber, w.EpisodeNumber, s.EpisodeRuntime })
                .Select(x => (long?)(db.Episodes
                    .Where(e => e.ShowTmdbId == x.TmdbId && e.SeasonNumber == x.SeasonNumber && e.EpisodeNumber == x.EpisodeNumber)
                    .Select(e => e.Runtime).FirstOrDefault() ?? x.EpisodeRuntime))
                .SumAsync(ct) ?? 0;
            minutes = movieMinutes + episodeMinutes;
        }
        return minutes;
    }

    /// <summary>The day itself, or the first day of its month or year.</summary>
    public static DateOnly Bucket(DateOnly d, HistoryUnit unit) => unit switch
    {
        HistoryUnit.Month => new DateOnly(d.Year, d.Month, 1),
        HistoryUnit.Year => new DateOnly(d.Year, 1, 1),
        _ => d,
    };

    private static DateOnly NextBucket(DateOnly start, HistoryUnit unit) => unit switch
    {
        HistoryUnit.Month => start.AddMonths(1),
        HistoryUnit.Year => start.AddYears(1),
        _ => start.AddDays(1),
    };

    /// <summary>
    /// Totals for each day (or month, or year) shown on this page, counting every matching play in it, so one
    /// split across two pages still shows its full total.
    /// </summary>
    private async Task<List<HistoryDay>> DayTotalsAsync(IQueryable<WatchEvent> q, List<HistoryEntry> page, string? tzId, CancellationToken ct, HistoryUnit unit = HistoryUnit.Day)
    {
        if (page.Count == 0) return [];
        var tz = ReviewService.Zone(tzId);
        DateOnly LocalDay(DateTimeOffset at) => Bucket(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, tz).DateTime), unit);
        DateTimeOffset Start(DateOnly d) { var local = d.ToDateTime(TimeOnly.MinValue); return new DateTimeOffset(local, tz.GetUtcOffset(local)); }

        var days = page.Where(e => !WatchDates.IsUnknown(e.WatchedAt)).Select(e => LocalDay(e.WatchedAt)).Distinct().ToList();
        var result = new List<HistoryDay>();
        if (days.Count > 0)
        {
            var from = Start(days.Min()).ToUniversalTime();
            var to = Start(NextBucket(days.Max(), unit)).ToUniversalTime();
            var plays = await q.Where(w => w.WatchedAt >= from && w.WatchedAt < to).ToListAsync(ct);
            var withRuntime = await ToHistoryAsync(plays, ct);
            var wanted = days.ToHashSet();
            result.AddRange(withRuntime.GroupBy(e => LocalDay(e.WatchedAt)).Where(g => wanted.Contains(g.Key))
                .Select(g => new HistoryDay(g.Key, g.Count(), g.Sum(e => (long)(e.Runtime ?? 0))))
                .OrderBy(d => days.IndexOf(d.Date!.Value)));   // same order as the page
        }
        if (page.Any(e => WatchDates.IsUnknown(e.WatchedAt)))
        {
            var unknown = await ToHistoryAsync(await q.Where(w => w.WatchedAt == WatchDates.Unknown).ToListAsync(ct), ct);
            result.Add(new HistoryDay(null, unknown.Count, unknown.Sum(e => (long)(e.Runtime ?? 0))));
        }
        return result;
    }

    private IQueryable<WatchEvent> FilterHistory(IQueryable<WatchEvent> q, HistoryQuery f)
    {
        if (f.Type == MediaType.Movie) q = q.Where(w => w.Type == MediaType.Movie);
        else if (f.Type is MediaType.Show or MediaType.Episode) q = q.Where(w => w.Type == MediaType.Episode);

        if (f.Source is { } source) q = q.Where(w => w.Source == source);

        // Any date bound leaves out plays whose date is unknown.
        if (f.From is not null || f.To is not null) q = q.Where(w => w.WatchedAt != WatchDates.Unknown);
        if (f.From is { } from) q = q.Where(w => w.WatchedAt >= from.ToUniversalTime());
        if (f.To is { } to) q = q.Where(w => w.WatchedAt < to.ToUniversalTime());

        if (!string.IsNullOrWhiteSpace(f.Genre))
        {
            var genre = f.Genre.Trim();
            var movies = db.Movies.Where(m => m.Genres.Contains(genre)).Select(m => m.TmdbId);
            var shows = db.Shows.Where(s => s.Genres.Contains(genre)).Select(s => s.TmdbId);
            q = q.Where(w => w.Type == MediaType.Movie ? movies.Contains(w.TmdbId) : shows.Contains(w.TmdbId));
        }

        return q;
    }

    /// <summary>These people's plays whose movie title, show name or episode name contains the text.</summary>
    private async Task<List<Guid>> SearchPlaysAsync(List<Guid> userIds, string text, CancellationToken ct)
    {
        var term = text.Trim().ToLower();
        var mine = userIds.Count == 1 ? db.WatchEvents.AsNoTracking().Where(w => w.UserId == userIds[0]) : db.WatchEvents.AsNoTracking().Where(w => userIds.Contains(w.UserId));
        var movieIds = await db.Movies.Where(m => m.Title.ToLower().Contains(term)).Select(m => m.TmdbId).ToListAsync(ct);
        var showIds = await db.Shows.Where(s => s.Name.ToLower().Contains(term)).Select(s => s.TmdbId).ToListAsync(ct);
        var byTitle = await mine.Where(w => w.Type == MediaType.Movie ? movieIds.Contains(w.TmdbId) : showIds.Contains(w.TmdbId))
            .Select(w => w.Id).ToListAsync(ct);
        // Episode names: only among shows this user has watched.
        var watchedShows = mine.Where(w => w.Type == MediaType.Episode).Select(w => w.TmdbId).Distinct();
        var byEpisode = await mine.Where(w => w.Type == MediaType.Episode)
            .Join(db.Episodes.Where(e => watchedShows.Contains(e.ShowTmdbId) && e.Name != null && e.Name.ToLower().Contains(term)),
                w => new { S = w.TmdbId, N = w.SeasonNumber ?? -1, E = w.EpisodeNumber ?? -1 },
                e => new { S = e.ShowTmdbId, N = e.SeasonNumber, E = e.EpisodeNumber }, (w, e) => w.Id)
            .ToListAsync(ct);
        return [.. byTitle.Union(byEpisode)];
    }

    /// <summary>Genres across everything the user has watched, most-watched first, for the history filter.</summary>
    public Task<List<string>> GetHistoryGenresAsync(Guid userId, CancellationToken ct) => GetHistoryGenresAsync([userId], ct);

    public async Task<List<string>> GetHistoryGenresAsync(IReadOnlyCollection<Guid> userIds, CancellationToken ct)
    {
        var people = userIds.ToList();
        var watched = await db.WatchEvents.Where(w => people.Contains(w.UserId))
            .GroupBy(w => new { w.Type, w.TmdbId }).Select(g => new { g.Key.Type, g.Key.TmdbId, Plays = g.Count() }).ToListAsync(ct);
        var (movies, shows) = await LoadMetaAsync(watched.Select(w => (w.Type == MediaType.Movie ? MediaType.Movie : MediaType.Show, w.TmdbId)), ct);
        var counts = new Dictionary<string, int>();
        foreach (var w in watched)
        {
            var genres = w.Type == MediaType.Movie ? movies.GetValueOrDefault(w.TmdbId)?.Genres : shows.GetValueOrDefault(w.TmdbId)?.Genres;
            foreach (var g in genres ?? []) counts[g] = counts.GetValueOrDefault(g) + w.Plays;
        }
        return counts.OrderByDescending(c => c.Value).Select(c => c.Key).ToList();
    }

    public async Task<List<HistoryEntry>> ToHistoryAsync(List<WatchEvent> rows, CancellationToken ct)
    {
        var movieIds = rows.Where(r => r.Type == MediaType.Movie).Select(r => r.TmdbId).Distinct().ToList();
        var showIds = rows.Where(r => r.Type == MediaType.Episode).Select(r => r.TmdbId).Distinct().ToList();
        var movies = await LiteMovies(movieIds).ToDictionaryAsync(m => m.TmdbId, ct);
        var shows = await LiteShows(showIds).ToDictionaryAsync(s => s.TmdbId, ct);
        // Only the seasons on this page, not every episode of every show (The Simpsons has 750+).
        var seasons = rows.Where(r => r.Type == MediaType.Episode).Select(r => r.SeasonNumber ?? 0).Distinct().ToList();
        var wanted = rows.Where(r => r.Type == MediaType.Episode).Select(r => (r.TmdbId, r.SeasonNumber ?? 0, r.EpisodeNumber ?? 0)).ToHashSet();
        var eps = (await db.Episodes.AsNoTracking().Where(e => showIds.Contains(e.ShowTmdbId) && seasons.Contains(e.SeasonNumber))
                .Select(e => new { e.ShowTmdbId, e.SeasonNumber, e.EpisodeNumber, e.Name, e.Runtime, e.StillPath }).ToListAsync(ct))
            .Where(e => wanted.Contains((e.ShowTmdbId, e.SeasonNumber, e.EpisodeNumber)))
            .ToDictionary(e => (e.ShowTmdbId, e.SeasonNumber, e.EpisodeNumber));

        return rows.Select(r =>
        {
            if (r.Type == MediaType.Movie)
            {
                var m = movies.GetValueOrDefault(r.TmdbId);
                return new HistoryEntry(r.Id, MediaType.Movie, r.TmdbId, m?.Title ?? $"Movie {r.TmdbId}",
                    null, null, null, m?.PosterPath, r.WatchedAt, r.Source, m?.Runtime, BackdropPath: m?.BackdropPath);
            }
            var s = shows.GetValueOrDefault(r.TmdbId);
            var e = eps.GetValueOrDefault((r.TmdbId, r.SeasonNumber ?? 0, r.EpisodeNumber ?? 0));
            return new HistoryEntry(r.Id, MediaType.Episode, r.TmdbId, s?.Name ?? $"Show {r.TmdbId}",
                r.SeasonNumber, r.EpisodeNumber, e?.Name, s?.PosterPath, r.WatchedAt, r.Source, e?.Runtime ?? s?.EpisodeRuntime,
                StillPath: e?.StillPath, BackdropPath: s?.BackdropPath);
        }).ToList();
    }

    /// <summary>The episodes (of these shows) the viewer has watched, to hide other people's episode titles as spoilers.</summary>
    public async Task<HashSet<(int Show, int? Season, int? Episode)>> SeenEpisodesAsync(Guid? viewer, IEnumerable<int> showIds, CancellationToken ct)
    {
        var ids = showIds.Distinct().ToList();
        if (viewer is not { } v || ids.Count == 0) return [];
        return (await db.WatchEvents.AsNoTracking().Where(w => w.UserId == v && w.Type == MediaType.Episode && ids.Contains(w.TmdbId))
                .Select(w => new { w.TmdbId, w.SeasonNumber, w.EpisodeNumber }).Distinct().ToListAsync(ct))
            .Select(x => (x.TmdbId, x.SeasonNumber, x.EpisodeNumber)).ToHashSet();
    }

    /// <summary>Premiere/finale badges on episode plays (EpisodeMarker).</summary>
    public async Task<List<HistoryEntry>> MarkEpisodesAsync(IReadOnlyList<HistoryEntry> entries, CancellationToken ct)
    {
        var marker = await EpisodeMarker.LoadAsync(db, entries.Where(e => e.Type == MediaType.Episode).Select(e => e.TmdbId), ct);
        return entries.Select(marker.Mark).ToList();
    }

    /// <summary>Marks someone else's episode plays with whether the viewer has seen them.</summary>
    public async Task<List<HistoryEntry>> MarkSeenByAsync(Guid? viewer, IReadOnlyList<HistoryEntry> entries, CancellationToken ct)
    {
        var seen = await SeenEpisodesAsync(viewer, entries.Where(e => e.Type == MediaType.Episode).Select(e => e.TmdbId), ct);
        return entries.Select(e => e.Type == MediaType.Episode && e.SeasonNumber is not null
            ? e with { YouWatched = seen.Contains((e.TmdbId, e.SeasonNumber, e.EpisodeNumber)) } : e).ToList();
    }

    /// <summary>The same for other people's check-ins.</summary>
    public async Task<List<NowWatchingDto>> MarkSeenByAsync(Guid? viewer, IReadOnlyList<NowWatchingDto> items, CancellationToken ct)
    {
        var seen = await SeenEpisodesAsync(viewer, items.Where(e => e.Type == MediaType.Episode).Select(e => e.TmdbId), ct);
        return items.Select(e => e.Type == MediaType.Episode
            ? e with { YouWatched = seen.Contains((e.TmdbId, e.SeasonNumber, e.EpisodeNumber)) } : e).ToList();
    }

    // ---------- Watchlist ----------

    public async Task AddToWatchlistAsync(Guid userId, MediaType type, int tmdbId, CancellationToken ct, DateTimeOffset? addedAt = null)
    {
        if (type is not (MediaType.Movie or MediaType.Show)) throw new TrackingException("Only movies and shows can be on the watchlist.");
        await EnsureMetaAsync(type, tmdbId, ct);
        if (await db.Watchlist.AnyAsync(w => w.UserId == userId && w.Type == type && w.TmdbId == tmdbId, ct)) return;
        db.Watchlist.Add(new WatchlistItem { UserId = userId, Type = type, TmdbId = tmdbId, AddedAt = addedAt ?? DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Marking something watched takes it off the watchlist, unless the user chose to keep it
    /// or to be asked (the app offers a "remove" button then; media servers just keep it).
    /// </summary>
    private async Task DropFromWatchlistAsync(Guid userId, MediaType type, int tmdbId, CancellationToken ct)
    {
        var json = await db.Users.Where(u => u.Id == userId).Select(u => u.PrefsJson).FirstOrDefaultAsync(ct);
        if (UserPrefsStore.Read(json).WatchlistOnWatch == WatchlistOnWatch.Remove) await RemoveFromWatchlistAsync(userId, type, tmdbId, ct);
    }

    public async Task RemoveFromWatchlistAsync(Guid userId, MediaType type, int tmdbId, CancellationToken ct)
    {
        var row = await db.Watchlist.FirstOrDefaultAsync(w => w.UserId == userId && w.Type == type && w.TmdbId == tmdbId, ct);
        if (row is not null) db.Watchlist.Remove(row);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<WatchlistEntry>> GetWatchlistAsync(Guid userId, CancellationToken ct)
    {
        var rows = await db.Watchlist.Where(w => w.UserId == userId).OrderByDescending(w => w.AddedAt).ToListAsync(ct);
        var (movies, shows) = await LoadMetaAsync(rows.Select(r => (r.Type, r.TmdbId)), ct);
        return rows.Select(r => r.Type == MediaType.Movie
                ? movies.TryGetValue(r.TmdbId, out var m) ? new WatchlistEntry(CatalogService.ToSummary(m), r.AddedAt, m.ReleaseDate) : null
                : shows.TryGetValue(r.TmdbId, out var s) ? new WatchlistEntry(CatalogService.ToSummary(s), r.AddedAt, s.FirstAirDate) : null)
            .OfType<WatchlistEntry>().ToList();
    }

    // ---------- Favorites ----------

    public async Task<List<FavoriteEntry>> GetFavoritesAsync(Guid userId, CancellationToken ct)
    {
        var rows = await db.Favorites.Where(f => f.UserId == userId).OrderBy(f => f.Rank).ThenBy(f => f.AddedAt).ToListAsync(ct);
        var (movies, shows) = await LoadMetaAsync(rows.Select(r => (r.Type, r.TmdbId)), ct);
        return rows.Select(r => r.Type == MediaType.Movie
                ? movies.TryGetValue(r.TmdbId, out var m) ? new FavoriteEntry(CatalogService.ToSummary(m), r.AddedAt) : null
                : shows.TryGetValue(r.TmdbId, out var s) ? new FavoriteEntry(CatalogService.ToSummary(s), r.AddedAt) : null)
            .OfType<FavoriteEntry>().ToList();
    }

    /// <summary>Up to four favorite movies and four favorite shows, Letterboxd-style.</summary>
    public const int MaxFavorites = FavoriteLimits.PerType;

    /// <summary>Adds to the end of the user's favorites (no-op if it's already one). Returns false if it was already there.</summary>
    public async Task<bool> AddFavoriteAsync(Guid userId, MediaType type, int tmdbId, CancellationToken ct, DateTimeOffset? addedAt = null)
    {
        if (type is not (MediaType.Movie or MediaType.Show)) throw new TrackingException("Only movies and shows can be favorites.");
        await EnsureMetaAsync(type, tmdbId, ct);
        if (await db.Favorites.AnyAsync(f => f.UserId == userId && f.Type == type && f.TmdbId == tmdbId, ct)) return false;
        if (await db.Favorites.CountAsync(f => f.UserId == userId && f.Type == type, ct) >= MaxFavorites)
            throw new TrackingException($"You already have {MaxFavorites} favorite {(type == MediaType.Movie ? "movies" : "shows")}. Remove one first (Favorites page).");
        var rank = await db.Favorites.Where(f => f.UserId == userId).MaxAsync(f => (int?)f.Rank, ct) ?? 0;
        db.Favorites.Add(new Favorite { UserId = userId, Type = type, TmdbId = tmdbId, Rank = rank + 1, AddedAt = addedAt ?? DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<bool> RemoveFavoriteAsync(Guid userId, MediaType type, int tmdbId, CancellationToken ct) =>
        await db.Favorites.Where(f => f.UserId == userId && f.Type == type && f.TmdbId == tmdbId).ExecuteDeleteAsync(ct) > 0;

    /// <summary>Puts the favorites in the given order; any not listed keep their relative order after them.</summary>
    public async Task ReorderFavoritesAsync(Guid userId, IReadOnlyList<FavoriteRequest> order, CancellationToken ct)
    {
        var rows = await db.Favorites.Where(f => f.UserId == userId).OrderBy(f => f.Rank).ToListAsync(ct);
        var ranked = order.Select(o => rows.FirstOrDefault(r => r.Type == o.Type && r.TmdbId == o.TmdbId)).OfType<Favorite>()
            .Concat(rows).Distinct().ToList();
        for (var i = 0; i < ranked.Count; i++) ranked[i].Rank = i + 1;
        await db.SaveChangesAsync(ct);
    }

    // ---------- Ratings ----------

    /// <summary>The whole-number bucket a rating counts in for charts: 8.1 and 8.9 are both 8s.</summary>
    public static int Bucket(double rating) => Math.Clamp((int)Math.Floor(rating + 1e-9), 1, 10);

    public async Task RateAsync(Guid userId, RatingRequest req, CancellationToken ct, DateTimeOffset? ratedAt = null)
    {
        if (double.IsNaN(req.Rating) || req.Rating is < 1 or > 10) throw new TrackingException("Ratings are 1 to 10.");
        if (!RatingThumbs.Is(req.Rating)) req = req with { Rating = Math.Round(req.Rating, 1, MidpointRounding.AwayFromZero) };   // a thumb keeps its marker value
        int? season = null, episode = null;
        if (req.Type == MediaType.Episode)
        {
            if (req.SeasonNumber is null || req.EpisodeNumber is null) throw new TrackingException("Episode ratings need a season and episode.");
            (season, episode) = (req.SeasonNumber, req.EpisodeNumber);
            await EnsureMetaAsync(MediaType.Show, req.TmdbId, ct);
        }
        else
        {
            // A show with a season number rates that season.
            if (req.Type == MediaType.Show && req.SeasonNumber is { } sn) season = sn;
            await EnsureMetaAsync(req.Type, req.TmdbId, ct);
        }

        var row = await db.Ratings.FirstOrDefaultAsync(r => r.UserId == userId && r.Type == req.Type && r.TmdbId == req.TmdbId
                                                             && r.SeasonNumber == season && r.EpisodeNumber == episode, ct);
        if (row is null)
        {
            row = new Rating { UserId = userId, Type = req.Type, TmdbId = req.TmdbId, SeasonNumber = season, EpisodeNumber = episode };
            db.Ratings.Add(row);
        }
        row.Value = req.Rating;
        row.RatedAt = ratedAt ?? DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task UnrateAsync(Guid userId, MediaType type, int tmdbId, int? season, int? episode, CancellationToken ct) =>
        await db.Ratings.Where(r => r.UserId == userId && r.Type == type && r.TmdbId == tmdbId
                                    && r.SeasonNumber == season && r.EpisodeNumber == episode).ExecuteDeleteAsync(ct);

    public async Task<List<RatingEntry>> GetRatingsAsync(Guid userId, MediaType? type, CancellationToken ct)
    {
        var q = db.Ratings.AsNoTracking().Where(r => r.UserId == userId);
        if (type is not null) q = q.Where(r => r.Type == type);
        return await RatingEntriesAsync(await q.OrderByDescending(r => r.RatedAt).ToListAsync(ct), ct);
    }

    /// <summary>A profile's best-rated movies and shows, picked in the database rather than after loading every rating.</summary>
    public async Task<List<RatingEntry>> TopRatedAsync(Guid userId, int count, CancellationToken ct) =>
        await RatingEntriesAsync(await db.Ratings.AsNoTracking()
            .Where(r => r.UserId == userId && r.SeasonNumber == null && (r.Type == MediaType.Movie || r.Type == MediaType.Show))
            .OrderByDescending(r => r.Value).ThenByDescending(r => r.RatedAt).Take(count).ToListAsync(ct), ct);

    private async Task<List<RatingEntry>> RatingEntriesAsync(List<Rating> rows, CancellationToken ct)
    {
        var (movies, shows) = await LoadMetaAsync(rows.Select(r => (r.Type == MediaType.Episode ? MediaType.Show : r.Type, r.TmdbId)), ct);
        return rows.Select(r =>
        {
            var (title, poster) = r.Type == MediaType.Movie
                ? (movies.GetValueOrDefault(r.TmdbId)?.Title, movies.GetValueOrDefault(r.TmdbId)?.PosterPath)
                : (shows.GetValueOrDefault(r.TmdbId)?.Name, shows.GetValueOrDefault(r.TmdbId)?.PosterPath);
            return new RatingEntry(r.Type, r.TmdbId, title ?? $"#{r.TmdbId}", r.SeasonNumber, r.EpisodeNumber, poster, r.Value, r.RatedAt);
        }).ToList();
    }

    // ---------- Progress, calendar, dashboard ----------

    public async Task<List<ShowProgressDto>> GetProgressAsync(Guid userId, CancellationToken ct)
    {
        var progress = await new ProgressCalculator(db).ForUserAsync(userId, null, ct);
        var marker = await EpisodeMarker.LoadAsync(db, progress.Where(p => p.NextEpisode is not null).Select(p => p.ShowTmdbId), ct);
        return progress.Select(marker.Mark).ToList();
    }

    /// <summary>Where you are in one show (what Progress and Up next show for it), or null if you haven't started it.</summary>
    public async Task<ShowProgressDto?> ProgressForAsync(Guid userId, int showId, CancellationToken ct)
    {
        var progress = (await new ProgressCalculator(db).ForUserAsync(userId, [showId], ct)).FirstOrDefault();
        if (progress is null) return null;
        var marker = await EpisodeMarker.LoadAsync(db, progress.NextEpisode is null ? [] : [showId], ct);
        return marker.Mark(progress);
    }

    /// <summary>How long away from a show before its page offers a "previously on" recap.</summary>
    public static readonly TimeSpan RecapAfter = TimeSpan.FromDays(30);

    /// <summary>
    /// Coming back to a show after a long break: when you last watched, and the last two episodes you saw before
    /// the next one up (their summaries can't spoil anything). Null when you're mid-binge, caught up or never started.
    /// </summary>
    public async Task<RecapDto?> RecapAsync(Guid userId, int showId, CancellationToken ct)
    {
        var plays = await db.WatchEvents.AsNoTracking()
            .Where(w => w.UserId == userId && w.Type == MediaType.Episode && w.TmdbId == showId && w.SeasonNumber != null && w.EpisodeNumber != null)
            .Select(w => new { S = w.SeasonNumber!.Value, E = w.EpisodeNumber!.Value, w.WatchedAt }).ToListAsync(ct);
        var dated = plays.Where(p => !WatchDates.IsUnknown(p.WatchedAt)).ToList();
        if (dated.Count == 0) return null;
        var last = dated.Max(p => p.WatchedAt);
        if (DateTimeOffset.UtcNow - last < RecapAfter) return null;

        var progress = (await new ProgressCalculator(db).ForUserAsync(userId, [showId], ct)).FirstOrDefault();
        if (progress is not { NextEpisode: { } next } || progress.Status == ShowTrackStatus.Dropped) return null;

        // The last two episodes you've seen that come before the next one (in this order of seasons).
        var before = plays.GroupBy(p => (p.S, p.E))
            .Select(g => (g.Key.S, g.Key.E, At: g.Max(p => p.WatchedAt)))
            .Where(p => p.S > 0 || next.SeasonNumber == 0)
            .Where(p => (p.S, p.E).CompareTo((next.SeasonNumber, next.EpisodeNumber)) < 0)
            .OrderByDescending(p => p.S).ThenByDescending(p => p.E).Take(2).ToList();
        if (before.Count == 0) return null;
        var seasons = before.Select(b => b.S).Distinct().ToList();
        var meta = (await db.Episodes.AsNoTracking().Where(e => e.ShowTmdbId == showId && seasons.Contains(e.SeasonNumber)).ToListAsync(ct))
            .ToDictionary(e => (e.SeasonNumber, e.EpisodeNumber));
        var episodes = before.OrderBy(b => b.S).ThenBy(b => b.E).Select(b =>
        {
            var m = meta.GetValueOrDefault((b.S, b.E));
            return new RecapEpisode(b.S, b.E, m?.Name, m?.Overview, m?.StillPath, b.At);
        }).ToList();
        return new RecapDto(last, episodes, next);
    }

    public async Task<List<CalendarEntry>> GetCalendarAsync(Guid userId, DateOnly from, int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 1, 92);
        var to = from.AddDays(days);

        // Shows you've watched any of, or have on your watchlist, except dropped ones; and those you've turned
        // alerts on or off for (ShowAlert) either way.
        var watchedShows = db.WatchEvents.Where(w => w.UserId == userId && w.Type == MediaType.Episode).Select(w => w.TmdbId);
        var watchlistShows = db.Watchlist.Where(w => w.UserId == userId && w.Type == MediaType.Show).Select(w => w.TmdbId);
        var dropped = db.ShowStates.Where(x => x.UserId == userId && x.Status == ShowTrackStatus.Dropped).Select(x => x.ShowTmdbId);
        var alerts = await db.ShowAlerts.AsNoTracking().Where(a => a.UserId == userId).ToDictionaryAsync(a => a.ShowTmdbId, a => a.On, ct);
        var showIds = (await watchedShows.Union(watchlistShows).Where(id => !dropped.Contains(id)).ToListAsync(ct))
            .Where(id => alerts.GetValueOrDefault(id, true)).Concat(alerts.Where(a => a.Value).Select(a => a.Key)).Distinct().ToList();
        var started = (await watchedShows.Distinct().ToListAsync(ct)).ToHashSet();

        var episodes = await db.Episodes
            .Where(e => showIds.Contains(e.ShowTmdbId) && e.AirDate >= from && e.AirDate < to)
            .ToListAsync(ct);
        var shows = await LiteShows(showIds).ToDictionaryAsync(s => s.TmdbId, ct);
        var watched = (await db.WatchEvents
                .Where(w => w.UserId == userId && w.Type == MediaType.Episode && showIds.Contains(w.TmdbId))
                .Select(w => new { w.TmdbId, w.SeasonNumber, w.EpisodeNumber }).ToListAsync(ct))
            .Select(w => (w.TmdbId, w.SeasonNumber, w.EpisodeNumber)).ToHashSet();

        var networks = await db.Shows.AsNoTracking().Where(s => showIds.Contains(s.TmdbId))
            .Select(s => new { s.TmdbId, s.AirNetwork, s.Networks }).ToDictionaryAsync(s => s.TmdbId, s => s.AirNetwork ?? s.Networks.FirstOrDefault(), ct);
        var entries = episodes.Where(e => shows.ContainsKey(e.ShowTmdbId)).Select(e => new CalendarEntry(
            e.AirDate!.Value, MediaType.Episode, e.ShowTmdbId, shows[e.ShowTmdbId].Name, e.SeasonNumber, e.EpisodeNumber, e.Name,
            shows[e.ShowTmdbId].PosterPath, watched.Contains((e.ShowTmdbId, (int?)e.SeasonNumber, (int?)e.EpisodeNumber)),
            started.Contains(e.ShowTmdbId), e.AirStamp, networks.GetValueOrDefault(e.ShowTmdbId))).ToList();

        var watchlistMovies = await db.Watchlist
            .Where(w => w.UserId == userId && w.Type == MediaType.Movie)
            .Join(db.Movies, w => w.TmdbId, m => m.TmdbId, (w, m) => m)
            .Where(m => m.ReleaseDate >= from && m.ReleaseDate < to)
            .ToListAsync(ct);
        entries.AddRange(watchlistMovies.Select(m => new CalendarEntry(m.ReleaseDate!.Value, MediaType.Movie, m.TmdbId, m.Title, null, null, null, m.PosterPath, false)));

        // New movies and shows from people you follow (ones not already here through your watchlist or shows).
        var people = await db.PersonFollows.Where(f => f.UserId == userId).ToDictionaryAsync(f => f.PersonId, f => f.Name, ct);
        if (people.Count > 0)
        {
            var ids = people.Keys.ToList();
            var work = await db.PersonUpcoming.AsNoTracking().Where(u => ids.Contains(u.PersonId) && u.Date >= from && u.Date < to).ToListAsync(ct);
            var have = entries.Select(e => (e.Type == MediaType.Movie ? MediaType.Movie : MediaType.Show, e.TmdbId)).ToHashSet();
            var workMovies = work.Where(w => w.Type == MediaType.Movie).Select(w => w.TmdbId).Distinct().ToList();
            var seenMovies = (await db.WatchEvents.Where(w => w.UserId == userId && w.Type == MediaType.Movie && workMovies.Contains(w.TmdbId))
                .Select(w => w.TmdbId).Distinct().ToListAsync(ct)).ToHashSet();
            foreach (var g in work.GroupBy(w => (w.Type, w.TmdbId)))
            {
                if (have.Contains(g.Key) || (g.Key.Type == MediaType.Show && showIds.Contains(g.Key.TmdbId))) continue;
                var w = g.First();
                var via = string.Join(", ", g.Select(x => people[x.PersonId]).Distinct().Order());
                entries.Add(new CalendarEntry(w.Date!.Value, w.Type, w.TmdbId, w.Title, null, null, null, w.PosterPath,
                    w.Type == MediaType.Movie && seenMovies.Contains(w.TmdbId), Via: via));
            }
        }

        var marker = await EpisodeMarker.LoadAsync(db, entries.Where(e => e.Type == MediaType.Episode).Select(e => e.TmdbId), ct);
        return entries.Select(marker.Mark).OrderBy(e => e.Date).ThenBy(e => e.Title).ThenBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).ToList();
    }

    /// <summary>Your release-alert choice for a show and whether it alerts now (see ShowAlerts).</summary>
    public async Task<ShowAlertState> ShowAlertsAsync(Guid userId, int showId, CancellationToken ct)
    {
        var row = await db.ShowAlerts.AsNoTracking().FirstOrDefaultAsync(a => a.UserId == userId && a.ShowTmdbId == showId, ct);
        if (row is not null) return new ShowAlertState(row.On ? ShowAlerts.On : ShowAlerts.Off, row.On);
        var status = await db.ShowStates.Where(x => x.UserId == userId && x.ShowTmdbId == showId).Select(x => (ShowTrackStatus?)x.Status).FirstOrDefaultAsync(ct);
        var follows = await db.WatchEvents.AnyAsync(w => w.UserId == userId && w.Type == MediaType.Episode && w.TmdbId == showId, ct)
                      || await db.Watchlist.AnyAsync(w => w.UserId == userId && w.Type == MediaType.Show && w.TmdbId == showId, ct);
        return new ShowAlertState(ShowAlerts.Auto, follows && status is null or ShowTrackStatus.Watching);
    }

    public async Task<ShowAlertState> SetShowAlertsAsync(Guid userId, int showId, ShowAlerts setting, CancellationToken ct)
    {
        var row = await db.ShowAlerts.FirstOrDefaultAsync(a => a.UserId == userId && a.ShowTmdbId == showId, ct);
        if (setting == ShowAlerts.Auto) { if (row is not null) db.ShowAlerts.Remove(row); }
        else
        {
            // Alerts and the calendar need the show's episodes.
            if (setting == ShowAlerts.On && await catalog.EnsureShowAsync(showId, ct) is null) throw new TrackingException("Show not found.");
            if (row is null) db.ShowAlerts.Add(new ShowAlert { UserId = userId, ShowTmdbId = showId, On = setting == ShowAlerts.On });
            else { row.On = setting == ShowAlerts.On; row.UpdatedAt = DateTimeOffset.UtcNow; }
        }
        await db.SaveChangesAsync(ct);
        return await ShowAlertsAsync(userId, showId, ct);
    }

    public async Task SetShowStatusAsync(Guid userId, int showId, ShowTrackStatus status, CancellationToken ct)
    {
        var row = await db.ShowStates.FirstOrDefaultAsync(x => x.UserId == userId && x.ShowTmdbId == showId, ct);
        if (status == ShowTrackStatus.Watching)
        {
            if (row is not null) db.ShowStates.Remove(row);
        }
        else
        {
            if (await catalog.EnsureShowAsync(showId, ct) is null) throw new TrackingException("Show not found.");
            if (row is null) db.ShowStates.Add(new ShowState { UserId = userId, ShowTmdbId = showId, Status = status });
            else { row.Status = status; row.UpdatedAt = DateTimeOffset.UtcNow; }
        }
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Your rating, plays, lists and progress for one title or episode (the context menu's header and toggles).</summary>
    public async Task<ItemStatus> ItemStatusAsync(Guid userId, MediaType type, int tmdbId, int? season, int? episode, CancellationToken ct)
    {
        var isEpisode = type == MediaType.Episode || season is not null && episode is not null;
        var baseType = type == MediaType.Movie ? MediaType.Movie : MediaType.Show;
        var plays = db.WatchEvents.AsNoTracking().Where(w => w.UserId == userId && w.TmdbId == tmdbId);
        plays = baseType == MediaType.Movie ? plays.Where(w => w.Type == MediaType.Movie)
            : isEpisode ? plays.Where(w => w.Type == MediaType.Episode && w.SeasonNumber == season && w.EpisodeNumber == episode)
            : plays.Where(w => w.Type == MediaType.Episode);
        var count = await plays.CountAsync(ct);
        var last = count > 0 ? await plays.Where(w => w.WatchedAt > WatchDates.Unknown).MaxAsync(w => (DateTimeOffset?)w.WatchedAt, ct) : null;

        var ratings = db.Ratings.AsNoTracking().Where(r => r.UserId == userId && r.TmdbId == tmdbId);
        var rating = await (isEpisode
                ? ratings.Where(r => r.Type == MediaType.Episode && r.SeasonNumber == season && r.EpisodeNumber == episode)
                : ratings.Where(r => r.Type == baseType && r.SeasonNumber == null))
            .Select(r => (double?)r.Value).FirstOrDefaultAsync(ct);
        var onWatchlist = await db.Watchlist.AnyAsync(w => w.UserId == userId && w.Type == baseType && w.TmdbId == tmdbId, ct);
        var favorite = await db.Favorites.AnyAsync(f => f.UserId == userId && f.Type == baseType && f.TmdbId == tmdbId, ct);
        var notInterested = await db.NotInterested.AnyAsync(n => n.UserId == userId && n.Type == baseType && n.TmdbId == tmdbId, ct);
        var lists = await db.ListItems.Where(i => i.Type == baseType && i.TmdbId == tmdbId)
            .Join(db.Lists.Where(l => l.UserId == userId && l.DeletedAt == null), i => i.ListId, l => l.Id, (i, l) => l.Id)
            .Distinct().ToListAsync(ct);

        DateOnly? released = baseType == MediaType.Movie
            ? await db.Movies.Where(m => m.TmdbId == tmdbId).Select(m => m.ReleaseDate).FirstOrDefaultAsync(ct)
            : isEpisode
                ? await db.Episodes.Where(e => e.ShowTmdbId == tmdbId && e.SeasonNumber == season && e.EpisodeNumber == episode).Select(e => e.AirDate).FirstOrDefaultAsync(ct)
                : await db.Shows.Where(s => s.TmdbId == tmdbId).Select(s => s.FirstAirDate).FirstOrDefaultAsync(ct);

        var copies = isEpisode ? [] : LibraryService.Copies(await db.Library.AsNoTracking().Where(l => l.UserId == userId && l.Type == baseType && l.TmdbId == tmdbId).ToListAsync(ct));
        var status = new ItemStatus(count, last, rating, onWatchlist, favorite, notInterested, lists, released, Owned: copies.FirstOrDefault()?.Format, Copies: copies);
        if (baseType != MediaType.Show || isEpisode) return status;

        if ((await new ProgressCalculator(db).ForUserAsync(userId, [tmdbId], ct)).FirstOrDefault() is { } p)
            return status with { Watched = p.Watched, Aired = p.Aired, NextEpisode = p.NextEpisode, ShowStatus = p.Status, Rewatch = p.Rewatch, Completed = p.Completed };
        // Not started: the first aired episode is next.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var first = await db.Episodes.AsNoTracking().Where(e => e.ShowTmdbId == tmdbId && e.SeasonNumber > 0 && e.AirDate != null && e.AirDate <= today)
            .OrderBy(e => e.SeasonNumber).ThenBy(e => e.EpisodeNumber).FirstOrDefaultAsync(ct);
        var aired = await db.Episodes.CountAsync(e => e.ShowTmdbId == tmdbId && e.SeasonNumber > 0 && e.AirDate != null && e.AirDate <= today, ct);
        return status with { Aired = aired, NextEpisode = first is null ? null : new EpisodeRef(first.SeasonNumber, first.EpisodeNumber, first.Name, first.AirDate) };
    }

    public async Task<ShowTrackStatus> GetShowStatusAsync(Guid userId, int showId, CancellationToken ct) =>
        await db.ShowStates.Where(x => x.UserId == userId && x.ShowTmdbId == showId).Select(x => (ShowTrackStatus?)x.Status).FirstOrDefaultAsync(ct)
        ?? ShowTrackStatus.Watching;

    /// <summary>Each of the last <paramref name="days"/> days (today last), in the viewer's time zone: minutes and
    /// plays, episodes and movies apart. Days with nothing are there too, as zeros.</summary>
    public async Task<List<DayWatched>> GetLastDaysAsync(Guid userId, string? tz, int days, CancellationToken ct)
    {
        days = Math.Clamp(days, 7, 90);
        var zone = ReviewService.Zone(tz ?? await db.Users.Where(u => u.Id == userId).Select(u => u.TimeZone).FirstOrDefaultAsync(ct));
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone).DateTime);
        var from = today.AddDays(-(days - 1));
        var since = DateTimeOffset.UtcNow.AddDays(-(days + 1));
        var rows = await db.WatchEvents.AsNoTracking().Where(w => w.UserId == userId && w.WatchedAt >= since && w.WatchedAt > WatchDates.Unknown).ToListAsync(ct);
        var plays = await ToHistoryAsync(rows, ct);
        var byDay = plays.GroupBy(p => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(p.WatchedAt, zone).DateTime)).ToDictionary(g => g.Key);
        return [.. Enumerable.Range(0, days).Select(i => from.AddDays(i)).Select(d => byDay.TryGetValue(d, out var g)
            ? new DayWatched(d, g.Where(p => p.Type == MediaType.Episode).Sum(p => p.Runtime ?? 0), g.Where(p => p.Type == MediaType.Movie).Sum(p => p.Runtime ?? 0),
                g.Count(p => p.Type == MediaType.Episode), g.Count(p => p.Type == MediaType.Movie), g.Where(p => p.Type == MediaType.Episode).Select(p => p.TmdbId).Distinct().Count())
            : new DayWatched(d, 0, 0, 0, 0, 0))];
    }

    public async Task<DashboardDto> GetDashboardAsync(Guid userId, CancellationToken ct)
    {
        var progress = await GetProgressAsync(userId, ct);
        var me = await db.Users.Where(u => u.Id == userId).Select(u => new { u.UpNextSort, u.PrefsJson }).FirstOrDefaultAsync(ct);
        var prefs = UserPrefsStore.Read(me?.PrefsJson);
        var upNext = UpNextSorts.Apply(progress.Where(p => p.NextEpisode is not null && p.Status == ShowTrackStatus.Watching && !UpNextSorts.Stalled(p, DateTimeOffset.UtcNow)), me?.UpNextSort ?? UpNextSort.LastWatched)
            .Take(prefs.Count("upnext")).ToList();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var upcoming = (await GetCalendarAsync(userId, today, prefs.ComingUpDays, ct)).Take(prefs.Count("upcoming")).ToList();
        var recent = await db.WatchEvents.Where(w => w.UserId == userId)
            .NewestFirst().Take(prefs.PlaysFor("recent")).ToListAsync(ct);
        var history = await ToHistoryAsync(recent, ct);
        var marker = await EpisodeMarker.LoadAsync(db, history.Where(h => h.Type == MediaType.Episode).Select(h => h.TmdbId), ct);
        return new DashboardDto(upNext, upcoming, history.Select(marker.Mark).ToList());
    }

    // ---------- Stats ----------

    public async Task<bool> FirstWatchesOnlyAsync(Guid userId, CancellationToken ct) =>
        !UserPrefsStore.Read(await db.Users.Where(u => u.Id == userId).Select(u => u.PrefsJson).FirstOrDefaultAsync(ct)).CountRewatches;

    /// <param name="kind">Just movies or just TV (MediaFilter); null for everything.</param>
    public async Task<StatsDto> GetStatsAsync(Guid userId, string? tzId, CancellationToken ct, MediaType? kind = null)
    {
        var tz = ReviewService.Zone(await ZoneIdAsync(userId, tzId, ct));
        var since = await TrackingSinceAsync(userId, ct);
        var watches = await db.WatchEvents.AsNoTracking().Where(w => w.UserId == userId)
            .Select(w => new { w.Type, w.TmdbId, w.SeasonNumber, w.EpisodeNumber, w.WatchedAt }).ToListAsync(ct);
        // "Don't count rewatches": each movie and episode counts once, at its first play.
        if (await FirstWatchesOnlyAsync(userId, ct))
            watches = watches.GroupBy(w => (w.Type, w.TmdbId, w.SeasonNumber, w.EpisodeNumber)).Select(g => g.MinBy(w => w.WatchedAt)!).ToList();
        watches = watches.Where(w => MediaFilter.Keeps(kind, w.Type)).ToList();

        var movieIds = watches.Where(w => w.Type == MediaType.Movie).Select(w => w.TmdbId).Distinct().ToList();
        var showIds = watches.Where(w => w.Type == MediaType.Episode).Select(w => w.TmdbId).Distinct().ToList();
        var movies = await LiteMovies(movieIds).ToDictionaryAsync(m => m.TmdbId, ct);
        var shows = await LiteShows(showIds).ToDictionaryAsync(s => s.TmdbId, ct);
        var runtimes = (await db.Episodes.AsNoTracking().Where(e => showIds.Contains(e.ShowTmdbId) && e.Runtime != null)
                .Select(e => new { e.ShowTmdbId, e.SeasonNumber, e.EpisodeNumber, e.Runtime }).ToListAsync(ct))
            .ToDictionary(e => (e.ShowTmdbId, e.SeasonNumber, e.EpisodeNumber), e => e.Runtime);

        long movieMinutes = 0, episodeMinutes = 0;
        var genres = new Dictionary<string, int>();
        foreach (var w in watches)
        {
            if (w.Type == MediaType.Movie)
            {
                var m = movies.GetValueOrDefault(w.TmdbId);
                movieMinutes += m?.Runtime ?? 0;
                foreach (var g in m?.Genres ?? []) genres[g] = genres.GetValueOrDefault(g) + 1;
            }
            else
            {
                var s = shows.GetValueOrDefault(w.TmdbId);
                episodeMinutes += runtimes.GetValueOrDefault((w.TmdbId, w.SeasonNumber ?? 0, w.EpisodeNumber ?? 0)) ?? s?.EpisodeRuntime ?? 0;
                foreach (var g in s?.Genres ?? []) genres[g] = genres.GetValueOrDefault(g) + 1;
            }
        }

        // Plays per month and per weekday only count plays logged as they happened (from the user's
        // "started tracking" day; see AppUser.TrackingSince), on the viewer's calendar.
        var now = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz);
        var months = Enumerable.Range(0, 12).Select(i => now.AddMonths(-11 + i)).Select(d => (d.Year, d.Month)).ToList();
        var tracked = watches.Where(w => !WatchDates.IsUnknown(w.WatchedAt))
            .Select(w => TimeZoneInfo.ConvertTime(w.WatchedAt, tz).DateTime)
            .Where(l => since is null || DateOnly.FromDateTime(l) >= since)
            .ToList();
        var byMonth = tracked.GroupBy(l => (l.Year, l.Month)).ToDictionary(g => g.Key, g => g.Count());

        var ratings = (await db.Ratings.Where(r => r.UserId == userId).Select(r => new { r.Type, r.Value }).ToListAsync(ct))
            .Where(r => MediaFilter.Keeps(kind, r.Type)).Select(r => r.Value).ToList();
        var weekdays = tracked.GroupBy(l => l.DayOfWeek).ToDictionary(g => g.Key, g => g.Count());

        return new StatsDto(
            MoviesWatched: movieIds.Count,
            MoviePlays: watches.Count(w => w.Type == MediaType.Movie),
            ShowsWatched: showIds.Count,
            EpisodesWatched: watches.Where(w => w.Type == MediaType.Episode).Select(w => (w.TmdbId, w.SeasonNumber, w.EpisodeNumber)).Distinct().Count(),
            EpisodePlays: watches.Count(w => w.Type == MediaType.Episode),
            MinutesMovies: movieMinutes,
            MinutesEpisodes: episodeMinutes,
            Ratings: ratings.Count,
            AverageRating: ratings.Count > 0 ? Math.Round(ratings.Average(), 2) : null,
            Genres: genres.OrderByDescending(g => g.Value).Take(12).Select(g => new CountBucket(g.Key, g.Value)).ToList(),
            PlaysByMonth: months.Select(m => new CountBucket(
                new DateTime(m.Year, m.Month, 1).ToString("MMM", CultureInfo.InvariantCulture), byMonth.GetValueOrDefault(m))).ToList(),
            RatingDistribution: Enumerable.Range(1, 10).Select(i => new CountBucket(i.ToString(), ratings.Count(r => Bucket(r) == i))).ToList(),
            PlaysByWeekday: Enum.GetValues<DayOfWeek>().Select(d => new CountBucket(d.ToString()[..3], weekdays.GetValueOrDefault(d))).ToList());
    }

    // ---------- Clearing data ----------

    /// <summary>
    /// Deletes the chosen kinds of data for movies and/or shows. History for shows also clears their
    /// rewatches and paused/dropped status; clearing everything also forgets past imports.
    /// </summary>
    /// <summary>
    /// Deletes the chosen parts. With <paramref name="before"/>, only what's dated earlier than it goes: plays
    /// by when they were watched (ones with no date stay, as they can't be placed), ratings by when they were
    /// given, watchlist, list, favorite and library entries by when they were added. Lists themselves, show
    /// statuses, rewatches and check-ins aren't dated history, so they stay too.
    /// </summary>
    public async Task<ClearDataResult> ClearAsync(Guid userId, ImportParts parts, CancellationToken ct, DateTimeOffset? before = null)
    {
        bool movies = parts.HasFlag(ImportParts.Movies), shows = parts.HasFlag(ImportParts.Shows);
        if (!movies && !shows) return new(0, 0, 0, 0);
        var all = before is null;
        var cutoff = before?.ToUniversalTime() ?? DateTimeOffset.MaxValue;   // Npgsql only takes UTC values
        var unknown = WatchDates.Unknown;
        int plays = 0, ratings = 0, watchlist = 0, lists = 0;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (parts.HasFlag(ImportParts.History))
        {
            plays = await db.WatchEvents.Where(w => w.UserId == userId
                && (movies && w.Type == MediaType.Movie || shows && w.Type != MediaType.Movie)
                && (all || (w.WatchedAt < cutoff && w.WatchedAt != unknown))).ExecuteDeleteAsync(ct);
            if (all)
            {
                await db.CheckIns.Where(c => c.UserId == userId
                    && (movies && c.Type == MediaType.Movie || shows && c.Type != MediaType.Movie)).ExecuteDeleteAsync(ct);
                if (shows)
                {
                    await db.Rewatches.Where(r => r.UserId == userId).ExecuteDeleteAsync(ct);
                    await db.ShowStates.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
                }
            }
        }
        if (parts.HasFlag(ImportParts.Ratings))
            ratings = await db.Ratings.Where(r => r.UserId == userId
                && (movies && r.Type == MediaType.Movie || shows && r.Type != MediaType.Movie) && r.RatedAt < cutoff).ExecuteDeleteAsync(ct);
        if (parts.HasFlag(ImportParts.Library))
            await db.Library.Where(l => l.UserId == userId
                && (movies && l.Type == MediaType.Movie || shows && l.Type != MediaType.Movie) && l.AddedAt < cutoff).ExecuteDeleteAsync(ct);
        if (parts.HasFlag(ImportParts.Watchlist))
            watchlist = await db.Watchlist.Where(w => w.UserId == userId
                && (movies && w.Type == MediaType.Movie || shows && w.Type != MediaType.Movie) && w.AddedAt < cutoff).ExecuteDeleteAsync(ct);
        if (parts.HasFlag(ImportParts.Lists))
        {
            lists += await db.Favorites.Where(f => f.UserId == userId
                && (movies && f.Type == MediaType.Movie || shows && f.Type != MediaType.Movie) && f.AddedAt < cutoff).ExecuteDeleteAsync(ct);
            if (movies && shows && all)
                lists += await db.Lists.Where(l => l.UserId == userId).ExecuteDeleteAsync(ct);
            else
                lists += await db.ListItems.Where(i => db.Lists.Any(l => l.Id == i.ListId && l.UserId == userId)
                    && (movies && i.Type == MediaType.Movie || shows && i.Type != MediaType.Movie) && i.AddedAt < cutoff).ExecuteDeleteAsync(ct);
        }
        if (parts == ImportParts.All && all)
        {
            await db.ImportJobs.Where(j => j.UserId == userId).ExecuteDeleteAsync(ct);
            await db.JellyfinEvents.Where(j => j.UserId == userId).ExecuteDeleteAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(plays, ratings, watchlist, lists);
    }

    // ---------- Helpers ----------

    public Task<DateOnly?> TrackingSinceAsync(Guid userId, CancellationToken ct) =>
        db.Users.Where(u => u.Id == userId).Select(u => u.TrackingSince).FirstOrDefaultAsync(ct);

    /// <summary>Re-matching moves library copies too; one the right title already has (same format and season) is just dropped.</summary>
    public static async Task MoveLibraryAsync(AppDbContext db, Guid userId, MediaType type, int from, int to, CancellationToken ct)
    {
        var libQ = db.Library.Where(l => l.UserId == userId && l.Type == type && l.TmdbId == from);
        await libQ.Where(l => db.Library.Any(t => t.UserId == userId && t.Type == type && t.TmdbId == to && t.Format == l.Format
                                                  && (t.SeasonNumber == l.SeasonNumber || (t.SeasonNumber == null && l.SeasonNumber == null)))).ExecuteDeleteAsync(ct);
        await libQ.ExecuteUpdateAsync(s => s.SetProperty(l => l.TmdbId, to), ct);
    }

    public async Task EnsureMetaAsync(MediaType type, int tmdbId, CancellationToken ct)
    {
        var ok = type switch
        {
            MediaType.Movie => await catalog.EnsureMovieAsync(tmdbId, ct) is not null,
            MediaType.Show => await catalog.EnsureShowAsync(tmdbId, ct) is not null,
            _ => false,
        };
        if (!ok) throw new TrackingException($"{type} {tmdbId} not found on TMDB.");
    }

    public async Task<(Dictionary<int, MovieMeta> Movies, Dictionary<int, ShowMeta> Shows)> LoadMetaAsync(
        IEnumerable<(MediaType Type, int TmdbId)> items, CancellationToken ct)
    {
        var list = items.ToList();
        var movieIds = list.Where(i => i.Type == MediaType.Movie).Select(i => i.TmdbId).Distinct().ToList();
        var showIds = list.Where(i => i.Type == MediaType.Show).Select(i => i.TmdbId).Distinct().ToList();
        return (await LiteMovies(movieIds).ToDictionaryAsync(m => m.TmdbId, ct),
                await LiteShows(showIds).ToDictionaryAsync(s => s.TmdbId, ct));
    }

    /// <summary>
    /// Movies with just what lists, posters and totals need: no cast, crew, studios or countries
    /// (those are JSON columns that make loading thousands of rows slow). Not tracked; don't save them.
    /// </summary>
    public IQueryable<MovieMeta> LiteMovies(IReadOnlyCollection<int> ids) => db.Movies.AsNoTracking().Where(m => ids.Contains(m.TmdbId))
        .Select(m => new MovieMeta
        {
            TmdbId = m.TmdbId, Title = m.Title, ReleaseDate = m.ReleaseDate, Runtime = m.Runtime, PosterPath = m.PosterPath,
            BackdropPath = m.BackdropPath, Genres = m.Genres, VoteAverage = m.VoteAverage, Overview = m.Overview,
        });

    /// <summary>Shows with just what lists, posters and totals need (see <see cref="LiteMovies"/>).</summary>
    public IQueryable<ShowMeta> LiteShows(IReadOnlyCollection<int> ids) => db.Shows.AsNoTracking().Where(s => ids.Contains(s.TmdbId))
        .Select(s => new ShowMeta
        {
            TmdbId = s.TmdbId, Name = s.Name, FirstAirDate = s.FirstAirDate, Status = s.Status, PosterPath = s.PosterPath,
            BackdropPath = s.BackdropPath, Genres = s.Genres, EpisodeRuntime = s.EpisodeRuntime, VoteAverage = s.VoteAverage, Overview = s.Overview,
        });
}
