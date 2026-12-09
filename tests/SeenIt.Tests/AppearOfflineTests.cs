using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;

namespace SeenIt.Tests;

/// <summary>Appear offline: what you do meanwhile is out of everyone else's sight, and all of it shows once you're back.</summary>
public class AppearOfflineTests
{
    private static readonly Guid Me = Guid.NewGuid(), Friend = Guid.NewGuid();

    private static async Task<(AppDbContext Db, DateTimeOffset Since)> Setup()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var since = DateTimeOffset.UtcNow.AddDays(-1);
        db.Users.AddRange(new AppUser { Id = Me, UserName = "me", OfflineSince = since }, new AppUser { Id = Friend, UserName = "friend" });
        db.WatchEvents.AddRange(
            new WatchEvent { UserId = Me, Type = MediaType.Movie, TmdbId = 1, WatchedAt = since.AddDays(-3), CreatedAt = since.AddDays(-3) },   // before
            new WatchEvent { UserId = Me, Type = MediaType.Movie, TmdbId = 2, WatchedAt = since.AddHours(2), CreatedAt = since.AddHours(2) },   // while offline
            new WatchEvent { UserId = Me, Type = MediaType.Movie, TmdbId = 3, WatchedAt = since.AddDays(-9), CreatedAt = since.AddHours(3) },  // logged while offline, backdated
            new WatchEvent { UserId = Friend, Type = MediaType.Movie, TmdbId = 4, WatchedAt = since.AddHours(1), CreatedAt = since.AddHours(1) });
        db.Ratings.Add(new Rating { UserId = Me, Type = MediaType.Movie, TmdbId = 2, Value = 9, RatedAt = since.AddHours(2) });
        db.CheckIns.Add(new CheckIn { UserId = Me, Type = MediaType.Movie, TmdbId = 5, StartedAt = DateTimeOffset.UtcNow, EndsAt = DateTimeOffset.UtcNow.AddHours(2) });
        await db.SaveChangesAsync();
        return (db, since);
    }

    private static async Task<int[]> MyPlays(AppDbContext db) => [.. (await db.WatchEvents.Where(w => w.UserId == Me).Select(w => w.TmdbId).ToListAsync()).Order()];

    [Fact]
    public async Task Others_see_only_what_happened_before()
    {
        var (db, _) = await Setup();
        db.HideOffline = true; db.Viewer = Friend;
        Assert.Equal(new[] { 1 }, await MyPlays(db));
        Assert.Empty(await db.Ratings.Where(r => r.UserId == Me).ToListAsync());
        Assert.Empty(await db.CheckIns.Where(c => c.UserId == Me).ToListAsync());     // not watching anything, as far as they know
        Assert.Single(await db.WatchEvents.Where(w => w.UserId == Friend).ToListAsync());   // their own: untouched
        db.Viewer = Guid.Empty;                                                         // signed out: the same
        Assert.Equal(new[] { 1 }, await MyPlays(db));
    }

    [Fact]
    public async Task You_see_everything_and_so_does_everyone_once_youre_back()
    {
        var (db, _) = await Setup();
        db.HideOffline = true; db.Viewer = Me;
        Assert.Equal(new[] { 1, 2, 3 }, await MyPlays(db));

        db.Users.Single(u => u.Id == Me).OfflineSince = null;
        await db.SaveChangesAsync();
        db.Viewer = Friend;
        Assert.Equal(new[] { 1, 2, 3 }, await MyPlays(db));                                    // with their real dates
        Assert.Single(await db.CheckIns.Where(c => c.UserId == Me).ToListAsync());
    }
}
