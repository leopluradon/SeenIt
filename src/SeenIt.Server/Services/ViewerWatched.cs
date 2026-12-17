using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;

namespace SeenIt.Server.Services;

/// <summary>
/// On someone else's ratings (their Ratings page, profile, year review): whether the viewer has seen each title, so
/// their rating can be spoiler-tagged (Settings → Spoilers → Scores). A movie or episode counts once played; a season
/// or show once any of its episodes is. Signed out, nothing counts as seen. Your own ratings are left as they are.
/// </summary>
public static class ViewerWatched
{
    private sealed record Play(MediaType Type, int TmdbId, int? SeasonNumber, int? EpisodeNumber);

    private static async Task<Func<MediaType, int, int?, int?, bool>> SeenAsync(AppDbContext db, Guid? viewer, IEnumerable<int> tmdbIds, CancellationToken ct)
    {
        if (viewer is not { } v) return (_, _, _, _) => false;
        var ids = tmdbIds.Distinct().ToList();
        var plays = await db.WatchEvents.AsNoTracking().Where(w => w.UserId == v && ids.Contains(w.TmdbId))
            .Select(w => new Play(w.Type, w.TmdbId, w.SeasonNumber, w.EpisodeNumber)).Distinct().ToListAsync(ct);
        return (type, id, season, episode) => type switch
        {
            MediaType.Movie => plays.Any(p => p.Type == MediaType.Movie && p.TmdbId == id),
            _ when episode is not null => plays.Any(p => p.Type == MediaType.Episode && p.TmdbId == id && p.SeasonNumber == season && p.EpisodeNumber == episode),
            _ when season is not null => plays.Any(p => p.Type == MediaType.Episode && p.TmdbId == id && p.SeasonNumber == season),
            _ => plays.Any(p => p.Type == MediaType.Episode && p.TmdbId == id),
        };
    }

    public static async Task<List<RatingEntry>> MarkAsync(AppDbContext db, Guid? viewer, Guid owner, List<RatingEntry> ratings, CancellationToken ct)
    {
        if (viewer == owner || ratings.Count == 0) return ratings;
        var seen = await SeenAsync(db, viewer, ratings.Select(r => r.TmdbId), ct);
        return [.. ratings.Select(r => r with { YouWatched = seen(r.Type, r.TmdbId, r.SeasonNumber, r.EpisodeNumber) })];
    }

    public static async Task<ReviewDto> MarkAsync(AppDbContext db, Guid? viewer, Guid owner, ReviewDto review, CancellationToken ct)
    {
        if (viewer == owner) return review;
        var all = review.TopShows.Concat(review.TopMovies).Concat(review.HighestRated).Concat(review.AllShows ?? []).Concat(review.AllMovies ?? []);
        var seen = await SeenAsync(db, viewer, all.Select(i => i.TmdbId), ct);
        List<ReviewItem> Mark(IEnumerable<ReviewItem> items) => [.. items.Select(i => i with { YouWatched = seen(i.Type, i.TmdbId, null, null) })];
        return review with
        {
            TopShows = Mark(review.TopShows), TopMovies = Mark(review.TopMovies), HighestRated = Mark(review.HighestRated),
            AllShows = review.AllShows is null ? null : Mark(review.AllShows), AllMovies = review.AllMovies is null ? null : Mark(review.AllMovies),
        };
    }
}
