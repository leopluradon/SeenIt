using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;

namespace SeenIt.Server.Services;

/// <summary>
/// Written reviews and diary entries (a review of one viewing). Each review has its own audience: anyone, friends
/// (people you follow who follow you back) or only you; new ones start from Settings → Privacy → Reviews. Reviews
/// marked as spoilers say whether the reader has seen the title, so the page can blur them until then.
/// </summary>
public class WrittenReviewService(AppDbContext db, TrackingService tracking)
{
    private const int MaxListed = 200;

    /// <summary>Reviews of one movie, show or episode that the viewer may read: their own first, then newest.</summary>
    public async Task<List<WrittenReviewDto>> ForTitleAsync(Guid? viewer, MediaType type, int tmdbId, int? season, int? episode, CancellationToken ct)
    {
        var friends = await FriendsAsync(viewer, ct);
        var rows = await Readable(db.WrittenReviews.AsNoTracking(), viewer, friends)
            .Where(r => r.Type == type && r.TmdbId == tmdbId && r.SeasonNumber == season && r.EpisodeNumber == episode)
            .OrderByDescending(r => r.CreatedAt).Take(MaxListed).ToListAsync(ct);
        var dtos = await ToDtosAsync(rows, viewer, friends, ct);
        return [.. dtos.OrderByDescending(d => d.Mine)];
    }

    /// <summary>Someone's reviews that the viewer may read, newest first (all of them for their own).</summary>
    public async Task<List<WrittenReviewDto>?> ForUserAsync(Guid? viewer, string userName, CancellationToken ct)
    {
        var normalized = userName.ToUpperInvariant();
        var owner = await db.Users.AsNoTracking().Where(u => u.NormalizedUserName == normalized).Select(u => (Guid?)u.Id).FirstOrDefaultAsync(ct);
        if (owner is not { } id) return null;
        var friends = await FriendsAsync(viewer, ct);
        var rows = await Readable(db.WrittenReviews.AsNoTracking(), viewer, friends)
            .Where(r => r.UserId == id).OrderByDescending(r => r.CreatedAt).Take(MaxListed).ToListAsync(ct);
        return await ToDtosAsync(rows, viewer, friends, ct);
    }

    public async Task<WrittenReviewDto> CreateAsync(Guid me, WrittenReviewRequest req, CancellationToken ct)
    {
        var review = new WrittenReview { UserId = me };
        await ApplyAsync(me, review, req, ct);
        db.WrittenReviews.Add(review);
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([review], me, [], ct)).Single();
    }

    public async Task<WrittenReviewDto?> UpdateAsync(Guid me, Guid id, WrittenReviewRequest req, CancellationToken ct)
    {
        if (await db.WrittenReviews.FirstOrDefaultAsync(r => r.Id == id && r.UserId == me, ct) is not { } review) return null;
        await ApplyAsync(me, review, req with { Type = review.Type, TmdbId = review.TmdbId, SeasonNumber = review.SeasonNumber, EpisodeNumber = review.EpisodeNumber }, ct);
        review.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        return (await ToDtosAsync([review], me, [], ct)).Single();
    }

    public async Task<bool> DeleteAsync(Guid me, Guid id, CancellationToken ct) =>
        await db.WrittenReviews.Where(r => r.Id == id && r.UserId == me).ExecuteDeleteAsync(ct) > 0;

    /// <summary>
    /// History rows that have a diary entry the viewer may read get its text (the owner's own history: all of theirs).
    /// </summary>
    public async Task<IReadOnlyList<HistoryEntry>> AttachAsync(Guid? viewer, Guid owner, IReadOnlyList<HistoryEntry> entries, CancellationToken ct)
    {
        var ids = entries.Select(e => e.Id).ToList();
        if (ids.Count == 0) return entries;
        var friends = await FriendsAsync(viewer, ct);
        var diary = (await Readable(db.WrittenReviews.AsNoTracking(), viewer, friends)
                .Where(r => r.UserId == owner && r.PlayId != null && ids.Contains(r.PlayId.Value))
                .OrderBy(r => r.CreatedAt).Select(r => new { PlayId = r.PlayId!.Value, r.Text, r.Spoilers }).ToListAsync(ct))
            // Someone else's spoiler entries aren't spelled out in a history list: their page has them, blurred.
            .GroupBy(r => r.PlayId).ToDictionary(g => g.Key, g => g.Last().Spoilers && viewer != owner ? "Diary entry (contains spoilers)" : g.Last().Text);
        return diary.Count == 0 ? entries : entries.Select(e => diary.TryGetValue(e.Id, out var text) ? e with { Review = text } : e).ToList();
    }

    private async Task ApplyAsync(Guid me, WrittenReview review, WrittenReviewRequest req, CancellationToken ct)
    {
        var text = req.Text.Trim();
        if (text.Length == 0) throw new TrackingException("Write something first.");
        if (text.Length > WrittenReviews.MaxLength) throw new TrackingException($"That's over {WrittenReviews.MaxLength:N0} characters.");
        if (req.Type is not (MediaType.Movie or MediaType.Show or MediaType.Episode)) throw new TrackingException("Reviews are of a movie, a show or an episode.");
        if (req.Type == MediaType.Episode && (req.SeasonNumber is null || req.EpisodeNumber is null)) throw new TrackingException("Which episode?");
        if (req.PlayId is { } playId)
        {
            // A diary entry: one of your own plays of this title.
            var play = await db.WatchEvents.AsNoTracking().FirstOrDefaultAsync(w => w.Id == playId && w.UserId == me, ct)
                       ?? throw new TrackingException("That play isn't in your history.");
            var matches = req.Type switch
            {
                MediaType.Movie => play.Type == MediaType.Movie && play.TmdbId == req.TmdbId,
                MediaType.Episode => play.Type == MediaType.Episode && play.TmdbId == req.TmdbId && play.SeasonNumber == req.SeasonNumber && play.EpisodeNumber == req.EpisodeNumber,
                _ => play.Type == MediaType.Episode && play.TmdbId == req.TmdbId,
            };
            if (!matches) throw new TrackingException("That play is of something else.");
        }
        var visibility = req.Visibility;
        if (visibility is null)
        {
            var owner = await db.Users.AsNoTracking().Where(u => u.Id == me).Select(u => new { u.Visibility, u.PrefsJson }).FirstAsync(ct);
            visibility = UserPrefsStore.Read(owner.PrefsJson).ReviewDefault(owner.Visibility);
        }
        if (!Enum.IsDefined(visibility.Value)) throw new TrackingException("Pick who can read it.");

        (review.Type, review.TmdbId) = (req.Type, req.TmdbId);
        (review.SeasonNumber, review.EpisodeNumber) = req.Type == MediaType.Episode ? (req.SeasonNumber, req.EpisodeNumber) : (null, null);
        review.Text = text;
        review.Spoilers = req.Spoilers;
        review.Visibility = visibility.Value;
        review.PlayId = req.PlayId;
    }

    /// <summary>People the viewer follows who follow them back.</summary>
    private async Task<HashSet<Guid>> FriendsAsync(Guid? viewer, CancellationToken ct)
    {
        if (viewer is not { } me) return [];
        var following = db.Follows.Where(f => f.FollowerId == me).Select(f => f.FolloweeId);
        return (await db.Follows.Where(f => f.FolloweeId == me && following.Contains(f.FollowerId)).Select(f => f.FollowerId).ToListAsync(ct)).ToHashSet();
    }

    /// <summary>Your own, everyone's public ones, and friends-only ones by your friends.</summary>
    private static IQueryable<WrittenReview> Readable(IQueryable<WrittenReview> q, Guid? viewer, HashSet<Guid> friends) =>
        viewer is { } me
            ? q.Where(r => r.UserId == me || r.Visibility == ProfileVisibility.Public || (r.Visibility == ProfileVisibility.Friends && friends.Contains(r.UserId)))
            : q.Where(r => r.Visibility == ProfileVisibility.Public);

    private async Task<List<WrittenReviewDto>> ToDtosAsync(List<WrittenReview> rows, Guid? viewer, HashSet<Guid> friends, CancellationToken ct)
    {
        if (rows.Count == 0) return [];
        var authorIds = rows.Select(r => r.UserId).Distinct().ToList();
        var authors = await db.Users.AsNoTracking().Where(u => authorIds.Contains(u.Id))
            .Select(u => new { u.Id, u.UserName, u.DisplayName, u.AvatarVersion }).ToDictionaryAsync(u => u.Id, ct);
        var following = viewer is { } v
            ? (await db.Follows.Where(f => f.FollowerId == v && authorIds.Contains(f.FolloweeId)).Select(f => f.FolloweeId).ToListAsync(ct)).ToHashSet()
            : [];
        var followers = viewer is { } v2
            ? (await db.Follows.Where(f => f.FolloweeId == v2 && authorIds.Contains(f.FollowerId)).Select(f => f.FollowerId).ToListAsync(ct)).ToHashSet()
            : [];

        var (movies, shows) = await tracking.LoadMetaAsync(rows.Select(r => (r.Type == MediaType.Movie ? MediaType.Movie : MediaType.Show, r.TmdbId)).Distinct(), ct);
        var playIds = rows.Where(r => r.PlayId != null).Select(r => r.PlayId!.Value).ToList();
        var playedAt = await db.WatchEvents.AsNoTracking().Where(w => playIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.WatchedAt, ct);
        var watched = await WatchedAsync(viewer, rows, ct);

        return rows.Select(r =>
        {
            var a = authors.GetValueOrDefault(r.UserId);
            var author = a is null ? new UserCard("?", null, false, false)
                : new UserCard(a.UserName!, a.DisplayName, following.Contains(a.Id), followers.Contains(a.Id), AvatarService.Path(a.UserName!, a.AvatarVersion));
            var (title, poster) = r.Type == MediaType.Movie
                ? movies.TryGetValue(r.TmdbId, out var m) ? (m.Title, m.PosterPath) : ("", null)
                : shows.TryGetValue(r.TmdbId, out var s) ? (s.Name, s.PosterPath) : ("", null);
            return new WrittenReviewDto(r.Id, author, r.UserId == viewer, r.Type, r.TmdbId, r.SeasonNumber, r.EpisodeNumber, title, poster,
                r.Text, r.Spoilers, r.Visibility, r.CreatedAt, r.UpdatedAt, r.PlayId,
                r.PlayId is { } pid && playedAt.TryGetValue(pid, out var at) ? at : null,
                !r.Spoilers || r.UserId == viewer || watched.Contains((r.Type, r.TmdbId, r.SeasonNumber, r.EpisodeNumber)));
        }).ToList();
    }

    /// <summary>Which of these the viewer has seen: a movie or an episode played, a show with every aired episode seen.</summary>
    private async Task<HashSet<(MediaType, int, int?, int?)>> WatchedAsync(Guid? viewer, List<WrittenReview> rows, CancellationToken ct)
    {
        var seen = new HashSet<(MediaType, int, int?, int?)>();
        if (viewer is not { } me || !rows.Any(r => r.Spoilers && r.UserId != me)) return seen;
        var spoilers = rows.Where(r => r.Spoilers && r.UserId != me).ToList();
        var movieIds = spoilers.Where(r => r.Type == MediaType.Movie).Select(r => r.TmdbId).Distinct().ToList();
        foreach (var id in await db.WatchEvents.Where(w => w.UserId == me && w.Type == MediaType.Movie && movieIds.Contains(w.TmdbId)).Select(w => w.TmdbId).Distinct().ToListAsync(ct))
            seen.Add((MediaType.Movie, id, null, null));
        var showIds = spoilers.Where(r => r.Type != MediaType.Movie).Select(r => r.TmdbId).Distinct().ToList();
        if (showIds.Count > 0)
        {
            var episodes = (await db.WatchEvents.Where(w => w.UserId == me && w.Type == MediaType.Episode && showIds.Contains(w.TmdbId))
                    .Select(w => new { w.TmdbId, w.SeasonNumber, w.EpisodeNumber }).Distinct().ToListAsync(ct));
            foreach (var e in episodes) seen.Add((MediaType.Episode, e.TmdbId, e.SeasonNumber, e.EpisodeNumber));
            foreach (var p in await new ProgressCalculator(db).ForUserAsync(me, showIds, ct))
                if (p.Completed) seen.Add((MediaType.Show, p.ShowTmdbId, null, null));
        }
        return seen;
    }
}
