using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace SeenIt.Server.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<AppUser, IdentityRole<Guid>, Guid>(options)
{
    /// <summary>
    /// "Appear offline": on a web request (set by middleware) plays, ratings and reviews someone made while appearing
    /// offline, and their check-ins, are left out of every query unless they're the viewer's own. Background work leaves
    /// HideOffline off and sees everything. Viewer is Guid.Empty for someone signed out.
    /// </summary>
    public bool HideOffline { get; set; }
    public Guid Viewer { get; set; }

    public DbSet<MovieMeta> Movies => Set<MovieMeta>();
    public DbSet<ShowMeta> Shows => Set<ShowMeta>();
    public DbSet<EpisodeMeta> Episodes => Set<EpisodeMeta>();
    public DbSet<WatchEvent> WatchEvents => Set<WatchEvent>();
    public DbSet<WatchlistItem> Watchlist => Set<WatchlistItem>();
    public DbSet<Rating> Ratings => Set<Rating>();
    public DbSet<UserList> Lists => Set<UserList>();
    public DbSet<UserListItem> ListItems => Set<UserListItem>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
    public DbSet<JellyfinEvent> JellyfinEvents => Set<JellyfinEvent>();
    public DbSet<ShowState> ShowStates => Set<ShowState>();
    public DbSet<ShowAlert> ShowAlerts => Set<ShowAlert>();
    public DbSet<PersonCompletion> PersonCompletions => Set<PersonCompletion>();
    public DbSet<Poll> Polls => Set<Poll>();
    public DbSet<PollOption> PollOptions => Set<PollOption>();
    public DbSet<PollMember> PollMembers => Set<PollMember>();
    public DbSet<PollVote> PollVotes => Set<PollVote>();
    public DbSet<CheckIn> CheckIns => Set<CheckIn>();
    public DbSet<Follow> Follows => Set<Follow>();
    public DbSet<FollowRequest> FollowRequests => Set<FollowRequest>();
    public DbSet<Invite> Invites => Set<Invite>();
    public DbSet<ShowRewatch> Rewatches => Set<ShowRewatch>();
    public DbSet<ActivityEntry> Activity => Set<ActivityEntry>();
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<Favorite> Favorites => Set<Favorite>();
    public DbSet<CollectionMeta> Collections => Set<CollectionMeta>();
    public DbSet<Goal> Goals => Set<Goal>();
    public DbSet<EpisodeOrder> EpisodeOrders => Set<EpisodeOrder>();
    public DbSet<ShowWatchOrder> ShowWatchOrders => Set<ShowWatchOrder>();
    public DbSet<LetterboxdSync> LetterboxdSyncs => Set<LetterboxdSync>();
    public DbSet<ImdbRating> ImdbRatings => Set<ImdbRating>();
    public DbSet<ExternalScoreCache> ExternalScores => Set<ExternalScoreCache>();
    public DbSet<ServerState> ServerState => Set<ServerState>();
    public DbSet<UserAvatar> Avatars => Set<UserAvatar>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotInterested> NotInterested => Set<NotInterested>();
    public DbSet<Recommendation> Recommendations => Set<Recommendation>();
    public DbSet<PushSubscription> PushSubscriptions => Set<PushSubscription>();
    public DbSet<AppPushMessage> AppPushMessages => Set<AppPushMessage>();
    public DbSet<PersonFollow> PersonFollows => Set<PersonFollow>();
    public DbSet<PersonUpcoming> PersonUpcoming => Set<PersonUpcoming>();
    public DbSet<ListLike> ListLikes => Set<ListLike>();
    public DbSet<ListCollaborator> ListCollaborators => Set<ListCollaborator>();
    public DbSet<LibraryItem> Library => Set<LibraryItem>();
    public DbSet<TitleNote> Notes => Set<TitleNote>();
    public DbSet<WrittenReview> WrittenReviews => Set<WrittenReview>();
    public DbSet<RateSkip> RateSkips => Set<RateSkip>();
    public DbSet<MovieDuel> MovieDuels => Set<MovieDuel>();

    private bool checkingRecommendations;

    /// <summary>After saving new plays, tells the people who recommended those titles (RecommendationWatchAlerts).</summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        var plays = checkingRecommendations ? [] : ChangeTracker.Entries<WatchEvent>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (plays.Count > 0 && Database.IsRelational())
        {
            checkingRecommendations = true;
            // An alert is a nice-to-have: it must never fail the play that was just saved.
            try { await RecommendationWatchAlerts.NotifyAsync(this, plays, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Console.Error.WriteLine($"Recommendation watch alert failed: {ex}"); }
            try { await MissedEpisodeAlerts.CheckAsync(this, plays, cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Console.Error.WriteLine($"Missed episode check failed: {ex}"); }
            finally { checkingRecommendations = false; }
        }
        return saved;
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<AppUser>(e =>
        {
            e.HasIndex(u => u.JellyfinToken).IsUnique();
            e.Property(u => u.DisplayName).HasMaxLength(64);
            e.Property(u => u.Region).HasMaxLength(2);
        });

        b.Entity<MovieMeta>(e =>
        {
            e.HasKey(m => m.TmdbId);
            e.Property(m => m.TmdbId).ValueGeneratedNever();
            e.OwnsMany(m => m.Cast, o => o.ToJson());
            e.OwnsMany(m => m.Directors, o => o.ToJson());
        });

        b.Entity<ShowMeta>(e =>
        {
            e.HasKey(s => s.TmdbId);
            e.Property(s => s.TmdbId).ValueGeneratedNever();
            e.Ignore(s => s.IsOngoing);
            e.OwnsMany(s => s.Cast, o => o.ToJson());
            e.OwnsMany(s => s.Creators, o => o.ToJson());
        });

        b.Entity<EpisodeMeta>(e =>
        {
            e.HasKey(x => new { x.ShowTmdbId, x.SeasonNumber, x.EpisodeNumber });
            e.HasIndex(x => x.AirDate);
        });

        // "Appear offline" (see HideOffline): someone else's plays, ratings and reviews from while they appear offline,
        // and their check-ins, are out of sight on web requests.
        b.Entity<WatchEvent>().HasQueryFilter(w => !HideOffline || w.UserId == Viewer
            || !Users.Any(u => u.Id == w.UserId && u.OfflineSince != null && (w.CreatedAt >= u.OfflineSince || w.WatchedAt >= u.OfflineSince)));
        b.Entity<Rating>().HasQueryFilter(r => !HideOffline || r.UserId == Viewer || !Users.Any(u => u.Id == r.UserId && u.OfflineSince != null && r.RatedAt >= u.OfflineSince));
        b.Entity<CheckIn>().HasQueryFilter(c => !HideOffline || c.UserId == Viewer || !Users.Any(u => u.Id == c.UserId && u.OfflineSince != null));
        b.Entity<WrittenReview>().HasQueryFilter(r => !HideOffline || r.UserId == Viewer || !Users.Any(u => u.Id == r.UserId && u.OfflineSince != null && r.CreatedAt >= u.OfflineSince));
        b.Entity<WatchEvent>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.Type, x.TmdbId });
            e.HasIndex(x => new { x.UserId, x.WatchedAt });
            e.HasIndex(x => x.ImportJobId);
        });

        b.Entity<WatchlistItem>(e => e.HasIndex(x => new { x.UserId, x.Type, x.TmdbId }).IsUnique());

        b.Entity<Rating>(e =>
            e.HasIndex(x => new { x.UserId, x.Type, x.TmdbId, x.SeasonNumber, x.EpisodeNumber })
             .IsUnique()
             .AreNullsDistinct(false));

        b.Entity<UserList>(e =>
        {
            e.HasQueryFilter(x => x.DeletedAt == null);   // deleted lists wait a day for Undo, out of sight
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(2000);
            e.HasMany(x => x.Items).WithOne().HasForeignKey(i => i.ListId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<UserListItem>(e =>
        {
            e.HasIndex(x => new { x.ListId, x.Type, x.TmdbId }).IsUnique();
            e.Property(x => x.Note).HasMaxLength(500);
        });

        b.Entity<ImportJob>(e => e.HasIndex(x => new { x.UserId, x.CreatedAt }));
        b.Entity<JellyfinEvent>(e => e.HasIndex(x => new { x.UserId, x.ReceivedAt }));

        b.Entity<ShowState>(e => e.HasKey(x => new { x.UserId, x.ShowTmdbId }));
        b.Entity<ShowAlert>(e => e.HasKey(x => new { x.UserId, x.ShowTmdbId }));
        b.Entity<PersonCompletion>(e => e.HasKey(x => new { x.UserId, x.PersonId, x.Role }));
        // A poll's options, members and votes go with it; it goes with its owner, and a member's place and votes with them.
        b.Entity<Poll>(e =>
        {
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.OwnerId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Options).WithOne().HasForeignKey(x => x.PollId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Members).WithOne().HasForeignKey(x => x.PollId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Votes).WithOne().HasForeignKey(x => x.PollId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PollMember>(e => { e.HasKey(x => new { x.PollId, x.UserId }); e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade); });
        b.Entity<PollVote>(e => { e.HasKey(x => new { x.PollId, x.UserId, x.OptionId }); e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade); });
        b.Entity<CheckIn>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasIndex(x => x.EndsAt);
        });
        b.Entity<FollowRequest>(e =>
        {
            e.HasKey(x => new { x.RequesterId, x.TargetId });
            e.HasIndex(x => x.TargetId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.RequesterId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.TargetId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Follow>(e =>
        {
            e.HasKey(x => new { x.FollowerId, x.FolloweeId });
            e.HasIndex(x => x.FolloweeId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.FollowerId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.FolloweeId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<ShowRewatch>(e => e.HasIndex(x => new { x.UserId, x.ShowTmdbId }));
        b.Entity<Favorite>(e => e.HasKey(x => new { x.UserId, x.Type, x.TmdbId }));
        b.Entity<CollectionMeta>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.OwnsMany(x => x.Parts, o => o.ToJson());
        });
        b.Entity<MovieMeta>().HasIndex(x => x.CollectionId);
        b.Entity<Goal>(e => e.HasIndex(x => new { x.UserId, x.Year, x.Kind }).IsUnique());
        b.Entity<EpisodeOrder>(e =>
        {
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.Name).HasMaxLength(300);
            e.HasIndex(x => x.ShowTmdbId);
        });
        b.Entity<ShowWatchOrder>(e =>
        {
            e.HasKey(x => new { x.UserId, x.ShowTmdbId });
            e.Property(x => x.OrderId).HasMaxLength(64);
        });
        b.Entity<ImdbRating>(e =>
        {
            e.HasKey(x => x.ImdbId);
            e.Property(x => x.ImdbId).HasMaxLength(16);
        });
        b.Entity<ExternalScoreCache>(e => e.HasKey(x => new { x.Type, x.TmdbId }));
        b.Entity<NotInterested>(e => e.HasKey(x => new { x.UserId, x.Type, x.TmdbId }));
        b.Entity<RateSkip>(e => e.HasIndex(x => x.UserId));
        b.Entity<MovieDuel>(e => e.HasIndex(x => new { x.UserId, x.CreatedAt }));
        b.Entity<Recommendation>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ToId, x.CreatedAt });
            e.HasIndex(x => new { x.FromId, x.CreatedAt });
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.FromId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ToId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Notification>(e =>
        {
            e.HasOne<Recommendation>().WithMany().HasForeignKey(x => x.RecommendationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Recommendation>().WithMany().HasForeignKey(x => x.WatchedRecommendationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.FromUserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<PersonFollow>(e =>
        {
            e.HasKey(x => new { x.UserId, x.PersonId });
            e.HasIndex(x => x.PersonId);
            e.Property(x => x.Name).HasMaxLength(300);
        });
        b.Entity<PersonUpcoming>(e =>
        {
            e.HasKey(x => new { x.PersonId, x.Type, x.TmdbId });
            e.HasIndex(x => x.Date);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Role).HasMaxLength(300);
        });
        b.Entity<LibraryItem>(e =>
        {
            e.HasKey(x => x.Id);
            // Season is null for movies and whole shows; those still count as the same copy.
            e.HasIndex(x => new { x.UserId, x.Type, x.TmdbId, x.SeasonNumber, x.Format }).IsUnique().AreNullsDistinct(false);
        });
        b.Entity<WrittenReview>(e =>
        {
            e.HasIndex(x => new { x.Type, x.TmdbId, x.SeasonNumber, x.EpisodeNumber });
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => x.PlayId);
            e.Property(x => x.Text).HasMaxLength(SeenIt.Contracts.WrittenReviews.MaxLength);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<WatchEvent>().WithMany().HasForeignKey(x => x.PlayId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<TitleNote>(e =>
        {
            e.HasKey(x => new { x.UserId, x.Type, x.TmdbId });
            e.Property(x => x.Text).HasMaxLength(2000);
        });
        b.Entity<ListCollaborator>(e =>
        {
            e.HasKey(x => new { x.ListId, x.UserId });
            e.HasIndex(x => x.UserId);
            e.HasOne<UserList>().WithMany().HasForeignKey(x => x.ListId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ListLike>(e =>
        {
            e.HasKey(x => new { x.UserId, x.ListId });
            e.HasIndex(x => x.ListId);
            e.HasOne<UserList>().WithMany().HasForeignKey(x => x.ListId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Notification>(e =>
        {
            // One release alert per title/episode, but a recommendation of it, or a friend watching one you
            // recommended, are separate alerts about the same title; so are each poll's and each follower's.
            e.HasIndex(x => new { x.UserId, x.Type, x.TmdbId, x.SeasonNumber, x.EpisodeNumber, x.RecommendationId, x.WatchedRecommendationId, x.PollId, x.FromUserId, x.Kind })
                .IsUnique().AreNullsDistinct(false);
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.HasIndex(x => x.PushedAt).HasFilter("\"PushedAt\" IS NULL");   // the push worker's queue
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Detail).HasMaxLength(400);
        });
        b.Entity<AppUser>().HasIndex(u => u.CalendarToken).IsUnique();
        b.Entity<PushSubscription>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Endpoint).IsUnique();
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Endpoint).HasMaxLength(1000);
            e.Property(x => x.P256dh).HasMaxLength(200);
            e.Property(x => x.Auth).HasMaxLength(100);
            e.Property(x => x.Device).HasMaxLength(100);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AppPushMessage>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.SubscriptionId, x.CreatedAt });
            e.Property(x => x.PayloadJson).HasMaxLength(4000);
            e.HasOne<PushSubscription>().WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<UserAvatar>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasOne<AppUser>().WithOne().HasForeignKey<UserAvatar>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ServerState>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(64);
        });
        b.Entity<LetterboxdSync>(e =>
        {
            e.HasKey(x => x.UserId);
            e.Property(x => x.Username).HasMaxLength(64);
            e.Property(x => x.LastResult).HasMaxLength(300);
        });
        b.Entity<ActivityEntry>(e =>
        {
            e.HasIndex(x => x.At);
            e.HasIndex(x => new { x.UserId, x.At });
            e.Property(x => x.UserName).HasMaxLength(256);
            e.Property(x => x.Detail).HasMaxLength(500);
        });
        b.Entity<Deployment>(e =>
        {
            e.Property(x => x.Version).HasMaxLength(64);
            e.Property(x => x.Commit).HasMaxLength(64);
            e.Property(x => x.Subject).HasMaxLength(300);
        });
        b.Entity<Invite>(e =>
        {
            e.HasKey(x => x.Code);
            e.Property(x => x.Code).HasMaxLength(32);
            e.HasIndex(x => x.CreatedById);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.CreatedById).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.UsedById).OnDelete(DeleteBehavior.SetNull);
        });

        // Per-user rows go when the user does.
        foreach (var t in new[] { typeof(WatchEvent), typeof(WatchlistItem), typeof(Rating), typeof(ImportJob), typeof(JellyfinEvent), typeof(ShowState), typeof(CheckIn), typeof(ShowRewatch), typeof(Favorite), typeof(Goal), typeof(LetterboxdSync), typeof(ShowWatchOrder), typeof(Notification), typeof(NotInterested), typeof(ListLike), typeof(LibraryItem), typeof(TitleNote), typeof(PersonFollow), typeof(RateSkip), typeof(MovieDuel), typeof(ShowAlert), typeof(PersonCompletion) })
            b.Entity(t).HasOne(typeof(AppUser)).WithMany().HasForeignKey("UserId").OnDelete(DeleteBehavior.Cascade);
    }
}
