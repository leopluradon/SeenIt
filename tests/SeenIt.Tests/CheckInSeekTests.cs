using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;
using SeenIt.Server.Services;

namespace SeenIt.Tests;

/// <summary>Dragging your own check-in's progress bar: "I'm actually 30 minutes in".</summary>
public class CheckInSeekTests
{
    private static (AppDbContext Db, CheckInService CheckIns, Guid User) Setup(WatchSource source)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = new AppUser { UserName = "me", NormalizedUserName = "ME" };
        db.Users.Add(user);
        db.Movies.Add(new MovieMeta { TmdbId = 1, Title = "Heat", Runtime = 170 });
        var now = DateTimeOffset.UtcNow;
        db.CheckIns.Add(new CheckIn { UserId = user.Id, Type = MediaType.Movie, TmdbId = 1, StartedAt = now, EndsAt = now.AddMinutes(170),
            LastPingAt = now, Source = source });
        db.SaveChanges();
        var tracking = new TrackingService(db, null!);
        return (db, new CheckInService(db, null!, tracking, null!, new LiveHub()), user.Id);
    }

    [Fact]
    public async Task Moving_it_keeps_the_length_and_ends_that_much_sooner()
    {
        var (db, checkIns, user) = Setup(WatchSource.Manual);

        var moved = await checkIns.MoveAsync(user, 30, default);

        Assert.NotNull(moved);
        var row = await db.CheckIns.SingleAsync();
        Assert.Equal(170, (row.EndsAt - row.StartedAt).TotalMinutes, 0.01);
        Assert.Equal(30, (DateTimeOffset.UtcNow - row.StartedAt).TotalMinutes, 0.1);
        Assert.Equal(140, (row.EndsAt - DateTimeOffset.UtcNow).TotalMinutes, 0.1);
    }

    [Fact]
    public async Task It_can_not_be_moved_past_the_end()
    {
        var (db, checkIns, user) = Setup(WatchSource.Manual);
        await checkIns.MoveAsync(user, 500, default);
        var row = await db.CheckIns.SingleAsync();
        Assert.True(row.EndsAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task A_media_server_check_in_keeps_its_own_position()
    {
        var (db, checkIns, user) = Setup(WatchSource.Jellyfin);
        var before = (await db.CheckIns.SingleAsync()).StartedAt;

        Assert.Null(await checkIns.MoveAsync(user, 30, default));
        Assert.Equal(before, (await db.CheckIns.SingleAsync()).StartedAt);
    }
}
