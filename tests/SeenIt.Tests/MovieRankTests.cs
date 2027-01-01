using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;
using SeenIt.Server.Services;

namespace SeenIt.Tests;

public class MovieRankTests
{
    private static (AppDbContext Db, MovieRankService Rank, Guid User) Setup(int movies)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = Guid.NewGuid();
        for (var i = 1; i <= movies; i++)
        {
            db.Movies.Add(new MovieMeta { TmdbId = i, Title = $"Movie {i}" });
            db.WatchEvents.Add(new WatchEvent { UserId = user, Type = MediaType.Movie, TmdbId = i, WatchedAt = DateTimeOffset.UtcNow.AddDays(-i) });
        }
        db.Movies.Add(new MovieMeta { TmdbId = 99, Title = "Unseen" });
        db.SaveChanges();
        return (db, new MovieRankService(db), user);
    }

    [Fact]
    public async Task Pairs_are_two_different_movies_you_have_seen()
    {
        var (_, rank, user) = Setup(5);
        for (var i = 0; i < 50; i++)
        {
            var pair = await rank.PairAsync(user, RankScope.All, null, null, default);
            Assert.NotEqual(pair.A!.TmdbId, pair.B!.TmdbId);
            Assert.InRange(pair.A.TmdbId, 1, 5);
            Assert.InRange(pair.B.TmdbId, 1, 5);
        }
    }

    [Fact]
    public async Task Fewer_than_two_movies_gives_no_pair()
    {
        var (_, rank, user) = Setup(1);
        var pair = await rank.PairAsync(user, RankScope.All, null, null, default);
        Assert.Null(pair.A);
        Assert.Equal(1, pair.Progress.Movies);
    }

    [Fact]
    public async Task Voting_the_way_you_feel_puts_them_in_that_order()
    {
        var (_, rank, user) = Setup(6);
        // The lower the number, the better: answer every pair that way, as many times as it takes.
        for (var i = 0; i < 120; i++)
        {
            var p = await rank.PairAsync(user, RankScope.All, null, null, default);
            var (w, l) = p.A!.TmdbId < p.B!.TmdbId ? (p.A, p.B) : (p.B, p.A);
            await rank.VoteAsync(user, new RankVoteRequest(w.TmdbId, l.TmdbId), RankScope.All, null, null, default);
        }
        var ranking = await rank.RankingAsync(user, RankScope.All, null, null, default);
        Assert.Equal([1, 2, 3, 4, 5, 6], ranking.Select(r => r.Movie.TmdbId));
        Assert.Equal([1, 2, 3, 4, 5, 6], ranking.Select(r => r.Rank!.Value));
    }

    [Fact]
    public async Task Unvoted_movies_come_last_unranked()
    {
        var (_, rank, user) = Setup(3);
        await rank.VoteAsync(user, new RankVoteRequest(2, 1), RankScope.All, null, null, default);
        var ranking = await rank.RankingAsync(user, RankScope.All, null, null, default);
        Assert.Equal([2, 1, 3], ranking.Select(r => r.Movie.TmdbId));
        Assert.Null(ranking[2].Rank);
        Assert.Equal(1, ranking[0].Wins);
    }

    [Fact]
    public async Task Only_movies_you_have_seen_can_be_voted_on()
    {
        var (_, rank, user) = Setup(3);
        await Assert.ThrowsAsync<TrackingException>(() => rank.VoteAsync(user, new RankVoteRequest(1, 99), RankScope.All, null, null, default));
        await Assert.ThrowsAsync<TrackingException>(() => rank.VoteAsync(user, new RankVoteRequest(1, 1), RankScope.All, null, null, default));
    }

    [Fact]
    public async Task Undo_takes_back_the_latest_vote_and_offers_that_pair_again()
    {
        var (db, rank, user) = Setup(4);
        await rank.VoteAsync(user, new RankVoteRequest(1, 2), RankScope.All, null, null, default);
        await Task.Delay(5);
        await rank.VoteAsync(user, new RankVoteRequest(3, 4), RankScope.All, null, null, default);

        var again = await rank.UndoAsync(user, RankScope.All, null, null, default);

        Assert.Equal((3, 4), (again!.A!.TmdbId, again.B!.TmdbId));
        Assert.Equal(1, again.Progress.Votes);
        Assert.Equal(1, await db.MovieDuels.CountAsync());
    }

    [Fact]
    public async Task Each_ranking_uses_only_the_votes_between_its_own_movies()
    {
        var (db, rank, user) = Setup(4);
        // Rated: 1 and 2 only.
        db.Ratings.AddRange(new Rating { UserId = user, Type = MediaType.Movie, TmdbId = 1, Value = 6 },
                            new Rating { UserId = user, Type = MediaType.Movie, TmdbId = 2, Value = 9 });
        await db.SaveChangesAsync();
        await rank.VoteAsync(user, new RankVoteRequest(3, 1), RankScope.All, null, null, default);   // not both rated
        await rank.VoteAsync(user, new RankVoteRequest(2, 1), RankScope.All, null, null, default);

        var rated = await rank.RankingAsync(user, RankScope.Rated, null, null, default);
        Assert.Equal([2, 1], rated.Select(r => r.Movie.TmdbId));
        Assert.Equal((1, 0), (rated[0].Wins, rated[0].Losses));
        Assert.Equal((0, 1), (rated[1].Wins, rated[1].Losses));   // the loss to 3 isn't counted here
        Assert.Equal(9, rated[0].Rating);

        var all = await rank.RankingAsync(user, RankScope.All, null, null, default);
        Assert.Equal((0, 2), (all.Single(r => r.Movie.TmdbId == 1).Wins, all.Single(r => r.Movie.TmdbId == 1).Losses));

        for (var i = 0; i < 20; i++)
        {
            var p = await rank.PairAsync(user, RankScope.Rated, null, null, default);
            Assert.Equal([1, 2], new[] { p.A!.TmdbId, p.B!.TmdbId }.Order());
        }
    }

    [Fact]
    public async Task The_date_range_ranks_only_movies_watched_then()
    {
        var (_, rank, user) = Setup(6);   // movie i watched i days ago
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var pair = await rank.PairAsync(user, RankScope.Range, today.AddDays(-3), today.AddDays(-2), default);
        Assert.Equal(2, pair.Progress.Movies);
        Assert.Equal([2, 3], new[] { pair.A!.TmdbId, pair.B!.TmdbId }.Order());
    }
}
