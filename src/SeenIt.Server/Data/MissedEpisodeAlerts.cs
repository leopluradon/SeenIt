using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;

namespace SeenIt.Server.Data;

/// <summary>
/// "Did you watch The X-Files S01E13?": when a media server logs an episode, and the same season's episode two to four
/// before it was played just long enough earlier for the ones in between to have been watched too, those in between
/// probably were and their plays went missing (a lost scrobble). Each gets an alert (AlertKind.MissedEpisode) with when
/// it would have finished; marking it watched, from the alert or any other way, clears it. Runs after any save that adds
/// plays, but only looks at recent ones from Jellyfin, Plex or Kodi: imported history has plenty of deliberate gaps.
/// </summary>
public static class MissedEpisodeAlerts
{
    private const int MaxGap = 3;                                        // missing episodes in a row, at most
    private static readonly TimeSpan Slack = TimeSpan.FromHours(2);      // pauses, menus, a break between episodes
    private static readonly TimeSpan Recent = TimeSpan.FromDays(2);

    public static async Task CheckAsync(AppDbContext db, IReadOnlyList<WatchEvent> plays, CancellationToken ct)
    {
        // Whatever was just logged answers any "did you watch" about it.
        foreach (var p in plays.Where(p => p.Type == MediaType.Episode))
            await db.Notifications.Where(n => n.UserId == p.UserId && n.Kind == AlertKind.MissedEpisode && n.TmdbId == p.TmdbId
                    && n.SeasonNumber == p.SeasonNumber && n.EpisodeNumber == p.EpisodeNumber)
                .ExecuteDeleteAsync(ct);

        var now = DateTimeOffset.UtcNow;
        var added = new List<Notification>();
        foreach (var b in plays.Where(p => p.Type == MediaType.Episode && p.Source is WatchSource.Jellyfin or WatchSource.Plex or WatchSource.Kodi
                     && p.SeasonNumber is > 0 && p.EpisodeNumber is > 2 && now - p.WatchedAt < Recent))
        {
            int season = b.SeasonNumber!.Value, ep = b.EpisodeNumber!.Value;
            var episodes = await db.Episodes.AsNoTracking()
                .Where(e => e.ShowTmdbId == b.TmdbId && e.SeasonNumber == season && e.EpisodeNumber >= ep - MaxGap - 1 && e.EpisodeNumber <= ep)
                .ToDictionaryAsync(e => e.EpisodeNumber, ct);
            var earlier = await db.WatchEvents.AsNoTracking()
                .Where(w => w.UserId == b.UserId && w.Type == MediaType.Episode && w.TmdbId == b.TmdbId && w.SeasonNumber == season
                            && w.EpisodeNumber >= ep - MaxGap - 1 && w.EpisodeNumber < ep && w.WatchedAt < b.WatchedAt && w.WatchedAt > b.WatchedAt - TimeSpan.FromDays(1))
                .Select(w => new { w.EpisodeNumber, w.WatchedAt }).ToListAsync(ct);

            // The nearest earlier episode played in this sitting; those between it and this one have no play since.
            var a = earlier.OrderByDescending(w => w.EpisodeNumber).FirstOrDefault();
            if (a is null || a.EpisodeNumber == ep - 1) continue;
            var missing = Enumerable.Range(a.EpisodeNumber!.Value + 1, ep - a.EpisodeNumber.Value - 1).ToList();
            if (missing.Count > MaxGap || missing.Any(m => earlier.Any(w => w.EpisodeNumber == m))) continue;
            // Each must be a real, aired episode with a length, and the time between the two plays must fit them.
            if (missing.Any(m => !episodes.TryGetValue(m, out var e) || e.AirDate is not { } aired || aired > DateOnly.FromDateTime(now.UtcDateTime) || e.Runtime is not > 0)) continue;
            var minutes = missing.Sum(m => episodes[m].Runtime!.Value) + (episodes.TryGetValue(ep, out var be) ? be.Runtime ?? 0 : 0);
            var between = b.WatchedAt - a.WatchedAt;
            if (between < TimeSpan.FromMinutes(minutes * 0.6) || between > TimeSpan.FromMinutes(minutes) + Slack) continue;

            var show = await db.Shows.AsNoTracking().Where(s => s.TmdbId == b.TmdbId).Select(s => new { s.Name, s.PosterPath }).FirstOrDefaultAsync(ct);
            var user = await db.Users.AsNoTracking().Where(u => u.Id == b.UserId).Select(u => new { u.TimeZone, u.PrefsJson }).FirstOrDefaultAsync(ct);
            if (show is null || user is null || UserPrefsStore.Read(user.PrefsJson).DeliveryFor(AlertKind.MissedEpisode) == AlertDelivery.Off) continue;
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, Services.ReviewService.Zone(user.TimeZone)).DateTime);
            var finished = a.WatchedAt;
            foreach (var m in missing)
            {
                finished += TimeSpan.FromMinutes(episodes[m].Runtime!.Value);   // when it would have ended, watched straight through
                if (await db.Notifications.AnyAsync(n => n.UserId == b.UserId && n.Kind == AlertKind.MissedEpisode && n.TmdbId == b.TmdbId
                        && n.SeasonNumber == season && n.EpisodeNumber == m, ct)) continue;
                var title = $"Did you watch {show.Name} {Code(season, m)}?";
                added.Add(new Notification
                {
                    UserId = b.UserId, Kind = AlertKind.MissedEpisode, Type = MediaType.Episode, TmdbId = b.TmdbId, SeasonNumber = season, EpisodeNumber = m,
                    Title = title.Length > 300 ? title[..300] : title, PosterPath = show.PosterPath, Day = day, MissedAt = finished,
                    Detail = $"{WatchSources.Name(b.Source)} logged {Code(season, a.EpisodeNumber.Value)} and {Code(season, ep)}, but not this one",
                });
            }
        }
        if (added.Count == 0) return;
        db.Notifications.AddRange(added);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { foreach (var n in added) db.Entry(n).State = EntityState.Detached; }   // asked already
    }

    private static string Code(int season, int episode) => $"S{season:00}E{episode:00}";
}
