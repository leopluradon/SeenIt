using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SeenIt.Contracts;
using SeenIt.Server.Data;
using SeenIt.Server.Services;

namespace SeenIt.Tests;

public class AlertDeliveryTests
{
    [Fact]
    public void Every_kind_defaults_to_both_and_the_old_switch_still_counts()
    {
        Assert.All(Enum.GetValues<AlertKind>(), k => Assert.Equal(AlertDelivery.Both, UserPrefs.Default.DeliveryFor(k)));
        var old = UserPrefs.Default with { AlertRecWatched = false };
        Assert.Equal(AlertDelivery.Off, old.DeliveryFor(AlertKind.RecWatched));
        var chosen = old with { Alerts = new Dictionary<AlertKind, AlertDelivery> { [AlertKind.RecWatched] = AlertDelivery.Push } };
        Assert.Equal(AlertDelivery.Push, chosen.DeliveryFor(AlertKind.RecWatched));   // the new setting wins
        Assert.False(chosen.ListsAlert(AlertKind.RecWatched));
        Assert.True(chosen.PushesAlert(AlertKind.RecWatched));
        // Saved and read back (enum keys as names), junk dropped.
        var back = UserPrefsStore.Read(UserPrefsStore.Write(chosen with { Alerts = new Dictionary<AlertKind, AlertDelivery>
            { [AlertKind.Movie] = AlertDelivery.Off, [(AlertKind)99] = AlertDelivery.Alert } }));
        Assert.Equal(AlertDelivery.Off, back.DeliveryFor(AlertKind.Movie));
        Assert.Single(back.Alerts!);
    }

    [Fact]
    public async Task The_alerts_list_bell_and_push_each_follow_the_setting_per_kind()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var user = Guid.NewGuid();
        var prefs = UserPrefs.Default with { Alerts = new Dictionary<AlertKind, AlertDelivery>
            { [AlertKind.Movie] = AlertDelivery.Push, [AlertKind.Person] = AlertDelivery.Off, [AlertKind.Recommendation] = AlertDelivery.Alert } };
        db.Users.Add(new AppUser { Id = user, UserName = "sam", TimeZone = "UTC", PrefsJson = UserPrefsStore.Write(prefs) });
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        foreach (var (kind, i) in Enum.GetValues<AlertKind>().Select((k, i) => (k, i)))
            db.Notifications.Add(new Notification { UserId = user, Kind = kind, Type = MediaType.Movie, TmdbId = 100 + i, Title = kind.ToString(), Day = today });
        await db.SaveChangesAsync();

        var alerts = new ReleaseAlertService(db, null!, null!, new ConfigurationBuilder().Build(), NullLogger<ReleaseAlertService>.Instance);
        var list = await alerts.ListAsync(user, default);
        Assert.Equal(["Episode", "Follower", "MissedEpisode", "Poll", "RecWatched", "Recommendation", "WatchedWith"], list.Items.Select(i => i.Title).Order(StringComparer.Ordinal));   // Movie is push-only, Person off
        Assert.Equal(7, list.Unread);
        Assert.Equal(7, await alerts.UnreadAsync(user, default));
    }

    [Fact]
    public async Task Being_followed_alerts_you_once_per_follower()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        Guid sam = Guid.NewGuid(), poke = Guid.NewGuid(), kim = Guid.NewGuid();
        db.Users.AddRange(new AppUser { Id = sam, UserName = "sam", NormalizedUserName = "SAM", TimeZone = "UTC" },
            new AppUser { Id = poke, UserName = "pokeguy", NormalizedUserName = "POKEGUY" },
            new AppUser { Id = kim, UserName = "kim", NormalizedUserName = "KIM" });
        db.FollowRequests.Add(new FollowRequest { RequesterId = kim, TargetId = sam });
        await db.SaveChangesAsync();
        var live = new LiveHub();
        await FollowAlerts.AddAsync(db, live, poke, "sam", requested: false, default);
        await FollowAlerts.AddAsync(db, live, kim, "sam", requested: true, default);

        var alerts = new ReleaseAlertService(db, null!, null!, new ConfigurationBuilder().Build(), NullLogger<ReleaseAlertService>.Instance);
        var list = await alerts.ListAsync(sam, default);
        Assert.Equal(2, list.Unread);
        var p = list.Items.Single(i => i.From?.UserName == "pokeguy");
        Assert.Equal("pokeguy followed you", p.Title);
        Assert.False(p.FollowRequest);
        var k = list.Items.Single(i => i.From?.UserName == "kim");
        Assert.Equal("kim asked to follow you", k.Title);
        Assert.True(k.FollowRequest);

        // Unfollow and follow again: the same alert comes back as new, not a second one.
        foreach (var n in db.Notifications) n.ReadAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        await FollowAlerts.AddAsync(db, live, poke, "sam", requested: false, default);
        list = await alerts.ListAsync(sam, default);
        Assert.Equal(2, list.Items.Count);
        Assert.Equal(1, list.Unread);
    }
}
