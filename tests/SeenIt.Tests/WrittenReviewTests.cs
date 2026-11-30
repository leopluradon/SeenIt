using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;
using SeenIt.Server.Services;

namespace SeenIt.Tests;

/// <summary>Written reviews: each has its own audience (new ones from the default), diary entries, spoilers.</summary>
public class WrittenReviewTests
{
    private static readonly Guid Me = Guid.NewGuid(), Friend = Guid.NewGuid(), Fan = Guid.NewGuid(), Stranger = Guid.NewGuid();
    private const int Heat = 949, Other = 680;

    private static async Task<(WrittenReviewService, AppDbContext)> Setup(ProfileVisibility? reviewDefault = null)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        db.Users.Add(new AppUser { Id = Me, UserName = "me", NormalizedUserName = "ME", Visibility = ProfileVisibility.Public,
            PrefsJson = UserPrefsStore.Write(UserPrefs.Default with { ReviewVisibility = reviewDefault }) });
        db.Users.Add(new AppUser { Id = Friend, UserName = "friend", NormalizedUserName = "FRIEND" });
        db.Users.Add(new AppUser { Id = Fan, UserName = "fan", NormalizedUserName = "FAN" });
        db.Users.Add(new AppUser { Id = Stranger, UserName = "stranger", NormalizedUserName = "STRANGER" });
        // Friend and I follow each other; Fan follows me but I don't follow back.
        db.Follows.AddRange(new Follow { FollowerId = Me, FolloweeId = Friend }, new Follow { FollowerId = Friend, FolloweeId = Me },
            new Follow { FollowerId = Fan, FolloweeId = Me });
        db.Movies.Add(new MovieMeta { TmdbId = Heat, Title = "Heat" });
        db.Movies.Add(new MovieMeta { TmdbId = Other, Title = "Pulp Fiction" });
        await db.SaveChangesAsync();
        return (new WrittenReviewService(db, new TrackingService(db, null!)), db);
    }

    private static WrittenReviewRequest Heat_(string text, ProfileVisibility? who = null, bool spoilers = false, Guid? play = null) =>
        new(MediaType.Movie, Heat, null, null, text, spoilers, who, play);

    [Fact]
    public async Task Each_review_has_its_own_audience()
    {
        var (reviews, _) = await Setup();
        await reviews.CreateAsync(Me, Heat_("For anyone", ProfileVisibility.Public), default);
        await reviews.CreateAsync(Me, Heat_("For friends", ProfileVisibility.Friends), default);
        await reviews.CreateAsync(Me, Heat_("Just me", ProfileVisibility.Private), default);

        async Task<string[]> Read(Guid? who) => [.. (await reviews.ForTitleAsync(who, MediaType.Movie, Heat, null, null, default)).Select(r => r.Text).Order()];
        Assert.Equal(["For anyone", "For friends", "Just me"], await Read(Me));
        Assert.Equal(["For anyone", "For friends"], await Read(Friend));
        Assert.Equal(["For anyone"], await Read(Fan));        // follows me, but I don't follow back: not a friend
        Assert.Equal(["For anyone"], await Read(Stranger));
        Assert.Equal(["For anyone"], await Read(null));       // signed out
        Assert.Equal(["For anyone"], [.. (await reviews.ForUserAsync(Stranger, "me", default))!.Select(r => r.Text)]);
    }

    [Theory]
    [InlineData(ProfileVisibility.Private, ProfileVisibility.Private)]
    [InlineData(null, ProfileVisibility.Public)]   // no default of its own: same as the profile
    public async Task New_reviews_start_from_the_default_and_can_be_changed(ProfileVisibility? setting, ProfileVisibility expected)
    {
        var (reviews, _) = await Setup(setting);
        var r = await reviews.CreateAsync(Me, Heat_("Loved it"), default);
        Assert.Equal(expected, r.Visibility);

        var changed = await reviews.UpdateAsync(Me, r.Id, Heat_("Loved it", ProfileVisibility.Friends), default);
        Assert.Equal(ProfileVisibility.Friends, changed!.Visibility);
        Assert.Null(await reviews.UpdateAsync(Friend, r.Id, Heat_("Not yours"), default));   // only yours to change
    }

    [Fact]
    public async Task A_diary_entry_is_about_one_of_your_plays_of_that_title()
    {
        var (reviews, db) = await Setup();
        var play = new WatchEvent { UserId = Me, Type = MediaType.Movie, TmdbId = Heat, WatchedAt = DateTimeOffset.UtcNow.AddDays(-1) };
        var otherMovie = new WatchEvent { UserId = Me, Type = MediaType.Movie, TmdbId = Other, WatchedAt = DateTimeOffset.UtcNow };
        var theirs = new WatchEvent { UserId = Friend, Type = MediaType.Movie, TmdbId = Heat, WatchedAt = DateTimeOffset.UtcNow };
        db.WatchEvents.AddRange(play, otherMovie, theirs);
        await db.SaveChangesAsync();

        var entry = await reviews.CreateAsync(Me, Heat_("Rewatched, better the second time", ProfileVisibility.Friends, play: play.Id), default);
        Assert.Equal(play.WatchedAt, entry.WatchedAt);
        await Assert.ThrowsAsync<TrackingException>(() => reviews.CreateAsync(Me, Heat_("x", play: otherMovie.Id), default));
        await Assert.ThrowsAsync<TrackingException>(() => reviews.CreateAsync(Me, Heat_("x", play: theirs.Id), default));

        // It shows on that play in History: for me, and for a friend, but not for a stranger.
        HistoryEntry Row() => new(play.Id, MediaType.Movie, Heat, "Heat", null, null, null, null, play.WatchedAt, WatchSource.Manual);
        Assert.Equal("Rewatched, better the second time", (await reviews.AttachAsync(Me, Me, [Row()], default))[0].Review);
        Assert.Equal("Rewatched, better the second time", (await reviews.AttachAsync(Friend, Me, [Row()], default))[0].Review);
        Assert.Null((await reviews.AttachAsync(Stranger, Me, [Row()], default))[0].Review);
    }

    [Fact]
    public async Task Spoilers_say_whether_the_reader_has_seen_it()
    {
        var (reviews, db) = await Setup();
        await reviews.CreateAsync(Me, Heat_("The ending!", ProfileVisibility.Public, spoilers: true), default);
        db.WatchEvents.Add(new WatchEvent { UserId = Friend, Type = MediaType.Movie, TmdbId = Heat, WatchedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();

        Assert.True((await reviews.ForTitleAsync(Friend, MediaType.Movie, Heat, null, null, default)).Single().ViewerWatched);
        Assert.False((await reviews.ForTitleAsync(Stranger, MediaType.Movie, Heat, null, null, default)).Single().ViewerWatched);
        Assert.True((await reviews.ForTitleAsync(Me, MediaType.Movie, Heat, null, null, default)).Single().ViewerWatched);   // your own
    }

    [Fact]
    public async Task Empty_or_too_long_reviews_are_refused()
    {
        var (reviews, _) = await Setup();
        await Assert.ThrowsAsync<TrackingException>(() => reviews.CreateAsync(Me, Heat_("   "), default));
        await Assert.ThrowsAsync<TrackingException>(() => reviews.CreateAsync(Me, Heat_(new string('a', WrittenReviews.MaxLength + 1)), default));
    }
}
