using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;

namespace SeenIt.Server.Services;

/// <summary>
/// Movie ranking: two movies you've seen, you pick the one you liked more, over and over, and every movie you've
/// seen ends up in order. There are three rankings (RankScope): every movie you've seen, the ones you've rated, and
/// the ones you watched between two dates. They share the votes, but each is its own Elo, replayed (oldest first)
/// from only the votes between its movies, so undoing one or un-watching a movie just drops it from the replay.
/// The next pair favours movies with the fewest votes, against one scored close to it (that's where a vote tells the
/// most), with some random pairs mixed in.
/// </summary>
public class MovieRankService(AppDbContext db)
{
    private const double Start = 1500, K = 32;

    private sealed record Standing(RankMovie Movie, double Score, int Wins, int Losses)
    {
        public int Games => Wins + Losses;
    }

    /// <summary>The movies in a ranking: seen (any play), rated, or played between two dates (in your time zone).</summary>
    private async Task<List<int>> PoolAsync(Guid userId, RankScope scope, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var plays = db.WatchEvents.AsNoTracking().Where(w => w.UserId == userId && w.Type == MediaType.Movie);
        switch (scope)
        {
            case RankScope.Rated:
                return await db.Ratings.AsNoTracking().Where(r => r.UserId == userId && r.Type == MediaType.Movie)
                    .Select(r => r.TmdbId).Distinct().ToListAsync(ct);
            case RankScope.Range:
                var zone = ReviewService.Zone(await db.Users.Where(u => u.Id == userId).Select(u => u.TimeZone).FirstOrDefaultAsync(ct));
                DateTimeOffset At(DateOnly d) => new(TimeZoneInfo.ConvertTimeToUtc(d.ToDateTime(TimeOnly.MinValue), zone), TimeSpan.Zero);
                if (from is { } f) { var start = At(f); plays = plays.Where(w => w.WatchedAt >= start); }
                if (to is { } t) { var end = At(t.AddDays(1)); plays = plays.Where(w => w.WatchedAt < end); }
                plays = plays.Where(w => w.WatchedAt > WatchDates.Unknown);
                break;
        }
        return await plays.Select(w => w.TmdbId).Distinct().ToListAsync(ct);
    }

    private async Task<(Dictionary<int, Standing> Table, List<MovieDuel> Votes)> LoadAsync(Guid userId, RankScope scope, DateOnly? from, DateOnly? to,
        CancellationToken ct)
    {
        var seen = await PoolAsync(userId, scope, from, to, ct);
        var movies = (await db.Movies.AsNoTracking().Where(m => seen.Contains(m.TmdbId))
                .Select(m => new { m.TmdbId, m.Title, m.ReleaseDate, m.PosterPath }).ToListAsync(ct))
            .Select(m => new RankMovie(m.TmdbId, m.Title, m.ReleaseDate?.Year, m.PosterPath)).ToList();
        var score = movies.ToDictionary(m => m.TmdbId, _ => Start);
        var wins = movies.ToDictionary(m => m.TmdbId, _ => 0);
        var losses = movies.ToDictionary(m => m.TmdbId, _ => 0);

        var votes = await db.MovieDuels.AsNoTracking().Where(d => d.UserId == userId).OrderBy(d => d.CreatedAt).ToListAsync(ct);
        foreach (var v in votes)
        {
            if (!score.TryGetValue(v.WinnerTmdbId, out var w) || !score.TryGetValue(v.LoserTmdbId, out var l)) continue;
            var expected = 1 / (1 + Math.Pow(10, (l - w) / 400));
            score[v.WinnerTmdbId] = w + K * (1 - expected);
            score[v.LoserTmdbId] = l - K * (1 - expected);
            wins[v.WinnerTmdbId]++;
            losses[v.LoserTmdbId]++;
        }
        return (movies.ToDictionary(m => m.TmdbId, m => new Standing(m, score[m.TmdbId], wins[m.TmdbId], losses[m.TmdbId])), votes);
    }

    private static RankProgress Progress(Dictionary<int, Standing> table, List<MovieDuel> votes) =>
        new(votes.Count(v => table.ContainsKey(v.WinnerTmdbId) && table.ContainsKey(v.LoserTmdbId)),
            table.Values.Count(s => s.Games > 0), table.Count);

    public async Task<RankPair> PairAsync(Guid userId, RankScope scope, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var (table, votes) = await LoadAsync(userId, scope, from, to, ct);
        var progress = Progress(table, votes);
        if (table.Count < 2) return new RankPair(null, null, progress);

        var rng = Random.Shared;
        var all = table.Values.ToList();
        // How often each pair has met, so the same two don't keep coming back.
        votes = votes.Where(v => table.ContainsKey(v.WinnerTmdbId) && table.ContainsKey(v.LoserTmdbId)).ToList();
        var met = votes.GroupBy(v => Key(v.WinnerTmdbId, v.LoserTmdbId)).ToDictionary(g => g.Key, g => g.Count());
        var last = votes.Count > 0 ? Key(votes[^1].WinnerTmdbId, votes[^1].LoserTmdbId) : default;

        // First: one of the least-voted movies (the bottom quarter by votes, picked at random).
        var byGames = all.OrderBy(s => s.Games).ThenBy(_ => rng.Next()).ToList();
        var a = byGames[rng.Next(Math.Max(1, byGames.Count / 4))];

        // Second: usually one scored close to it, sometimes anything; pairs that have met least first.
        var others = all.Where(s => s.Movie.TmdbId != a.Movie.TmdbId && Key(s.Movie.TmdbId, a.Movie.TmdbId) != last).ToList();
        if (others.Count == 0) others = all.Where(s => s.Movie.TmdbId != a.Movie.TmdbId).ToList();
        var pool = rng.NextDouble() < 0.2
            ? others
            : others.OrderBy(s => Math.Abs(s.Score - a.Score)).Take(8).ToList();
        var fewest = pool.Min(s => met.GetValueOrDefault(Key(s.Movie.TmdbId, a.Movie.TmdbId)));
        pool = pool.Where(s => met.GetValueOrDefault(Key(s.Movie.TmdbId, a.Movie.TmdbId)) == fewest).ToList();
        var b = pool[rng.Next(pool.Count)];

        return rng.Next(2) == 0 ? new RankPair(a.Movie, b.Movie, progress) : new RankPair(b.Movie, a.Movie, progress);
    }

    private static (int, int) Key(int x, int y) => x < y ? (x, y) : (y, x);

    public async Task<RankPair> VoteAsync(Guid userId, RankVoteRequest req, RankScope scope, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        if (req.WinnerTmdbId == req.LoserTmdbId) throw new TrackingException("Pick one of two different movies.");
        var ids = new[] { req.WinnerTmdbId, req.LoserTmdbId };
        var seen = await db.WatchEvents.Where(w => w.UserId == userId && w.Type == MediaType.Movie && ids.Contains(w.TmdbId)).Select(w => w.TmdbId)
            .Union(db.Ratings.Where(r => r.UserId == userId && r.Type == MediaType.Movie && ids.Contains(r.TmdbId)).Select(r => r.TmdbId))
            .Distinct().CountAsync(ct);
        if (seen < 2) throw new TrackingException("Only movies you've seen can be ranked.");
        db.MovieDuels.Add(new MovieDuel { UserId = userId, WinnerTmdbId = req.WinnerTmdbId, LoserTmdbId = req.LoserTmdbId });
        await db.SaveChangesAsync(ct);
        return await PairAsync(userId, scope, from, to, ct);
    }

    /// <summary>Takes back the latest vote; returns its two movies, to vote on again.</summary>
    public async Task<RankPair?> UndoAsync(Guid userId, RankScope scope, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var latest = await db.MovieDuels.Where(d => d.UserId == userId).OrderByDescending(d => d.CreatedAt).FirstOrDefaultAsync(ct);
        if (latest is null) return null;
        db.MovieDuels.Remove(latest);
        await db.SaveChangesAsync(ct);
        var (table, votes) = await LoadAsync(userId, scope, from, to, ct);
        if (!table.TryGetValue(latest.WinnerTmdbId, out var w) || !table.TryGetValue(latest.LoserTmdbId, out var l))
            return await PairAsync(userId, scope, from, to, ct);
        return new RankPair(w.Movie, l.Movie, Progress(table, votes));
    }

    /// <summary>Your ranking, favorite first; movies not in any vote yet come last, unranked.</summary>
    public async Task<List<RankEntry>> RankingAsync(Guid userId, RankScope scope, DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var (table, _) = await LoadAsync(userId, scope, from, to, ct);
        // Your rating beside each: how the ranking and your scores compare.
        var ids = table.Keys.ToList();
        var ratings = await db.Ratings.AsNoTracking().Where(r => r.UserId == userId && r.Type == MediaType.Movie && ids.Contains(r.TmdbId))
            .GroupBy(r => r.TmdbId).Select(g => new { g.Key, Value = g.Max(r => r.Value) }).ToDictionaryAsync(r => r.Key, r => r.Value, ct);
        var ranked = table.Values.Where(s => s.Games > 0).OrderByDescending(s => s.Score).ThenByDescending(s => s.Wins)
            .Select((s, i) => new RankEntry(i + 1, s.Movie, s.Wins, s.Losses, ratings.GetValueOrDefault(s.Movie.TmdbId) is > 0 and var r ? r : null));
        var rest = table.Values.Where(s => s.Games == 0).OrderBy(s => s.Movie.Title)
            .Select(s => new RankEntry(null, s.Movie, 0, 0, ratings.GetValueOrDefault(s.Movie.TmdbId) is > 0 and var r ? r : null));
        return [.. ranked, .. rest];
    }

    public Task<int> ResetAsync(Guid userId, CancellationToken ct) =>
        db.MovieDuels.Where(d => d.UserId == userId).ExecuteDeleteAsync(ct);
}
