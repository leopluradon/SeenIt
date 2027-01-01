using Microsoft.AspNetCore.Identity;
using SeenIt.Contracts;

namespace SeenIt.Server.Data;

public class AppUser : IdentityUser<Guid>
{
    public string? DisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>"Appear offline" (Settings → Privacy): since when. What you watch, rate or review from then on, and
    /// what you're watching now, are hidden from everyone else until you turn it off (then it all shows, as dated).</summary>
    public DateTimeOffset? OfflineSince { get; set; }

    /// <summary>Secret in the user's Jellyfin webhook URL; identifies the user without a login.</summary>
    public string JellyfinToken { get; set; } = NewToken();
    public int JellyfinThresholdPercent { get; set; } = 90;

    /// <summary>Blur titles and descriptions of episodes the user hasn't watched.</summary>
    public bool HideSpoilers { get; set; } = true;
    /// <summary>Also blur those episodes' images.</summary>
    public bool BlurSpoilerImages { get; set; } = true;

    /// <summary>Home page sections the user has hidden (keys from UiPrefs.HomeSections).</summary>
    public List<string> HiddenHomeSections { get; set; } = [.. UiPrefs.HiddenByDefault];
    /// <summary>Home page section order (keys from UiPrefs.HomeSections); empty means the default.</summary>
    public List<string> HomeOrder { get; set; } = [];
    /// <summary>Color theme key (UiPrefs.Themes); null means the default.</summary>
    public string? Theme { get; set; }
    /// <summary>Rate as 1–10, 0.5–5 stars, or 1–10 with one decimal (stored as 1–10 either way).</summary>
    public RatingScale RatingScale { get; set; }
    /// <summary>Secret in the private calendar (iCal) feed URL.</summary>
    public string CalendarToken { get; set; } = NewToken();
    /// <summary>Email a digest on days something you follow comes out.</summary>
    public bool ReleaseEmails { get; set; }
    /// <summary>The last local day a release digest was emailed, so it goes once a day.</summary>
    public DateOnly? LastReleaseEmail { get; set; }

    /// <summary>Email the full export once a month.</summary>
    public bool MonthlyBackup { get; set; }
    /// <summary>The month (first day) the last backup email went out.</summary>
    public DateOnly? LastMonthlyBackup { get; set; }

    /// <summary>When the profile picture last changed (its URL's version); null when there's none.</summary>
    public long? AvatarVersion { get; set; }
    public UpNextSort UpNextSort { get; set; }
    /// <summary>UserPrefs as JSON; null = all defaults.</summary>
    public string? PrefsJson { get; set; }
    /// <summary>The profile's widgets (ProfileWidget[]) as JSON; null = the default profile.</summary>
    public string? ProfileLayoutJson { get; set; }
    /// <summary>"48d 7h" or "1,159h" for long stretches of time.</summary>
    public TimeFormat TimeFormat { get; set; }
    /// <summary>Bottom tab bar choice (keys from UiPrefs.Tabs); empty means the default.</summary>
    public List<string> Tabs { get; set; } = [];

    /// <summary>ISO 3166-1 country for "where to watch"; null means use the device's region.</summary>
    public string? Region { get; set; }
    public ProfileVisibility Visibility { get; set; } = ProfileVisibility.Friends;

    /// <summary>
    /// The day the user started logging as they watch. Plays before it were back-filled, so their
    /// timestamps say when they were entered, not watched; habit stats (weekday, hour, streaks) skip them.
    /// </summary>
    public DateOnly? TrackingSince { get; set; }

    /// <summary>IANA time zone for stats, reviews and "on this day"; null = whatever the device says.</summary>
    public string? TimeZone { get; set; }

    /// <summary>Plex account name to accept webhook events from; null accepts every account on the server.</summary>
    public string? PlexUsername { get; set; }

    /// <summary>Last time the app loaded the user's profile (updated at most every few minutes).</summary>
    public DateTimeOffset? LastSeenAt { get; set; }

    public static string NewToken() =>
        Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
}

// ---------- Cached TMDB metadata (shared by every user) ----------

/// <summary>A person on a title's credits, kept for review stats (top actors, directors).</summary>
public class PersonCredit
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? ProfilePath { get; set; }
}

public static class MetaVersions
{
    /// <summary>Bump when MovieMeta/ShowMeta gain fields, so cached rows are refetched.</summary>
    public const int Current = 4; // 3: movie countries stored as ISO codes; 4: movie collection ids
}

public class MovieMeta
{
    public int TmdbId { get; set; }
    public string Title { get; set; } = "";
    public DateOnly? ReleaseDate { get; set; }
    public int? Runtime { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public List<string> Genres { get; set; } = [];
    public string? ImdbId { get; set; }
    public double? VoteAverage { get; set; }
    public string? Overview { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public string? OriginalLanguage { get; set; }
    public List<string> Countries { get; set; } = [];
    public List<string> Studios { get; set; } = [];
    public List<PersonCredit> Cast { get; set; } = [];
    public List<PersonCredit> Directors { get; set; } = [];
    public int MetaVersion { get; set; }
    /// <summary>TMDB collection (franchise) the movie belongs to, if any.</summary>
    public int? CollectionId { get; set; }
}

public class ShowMeta
{
    public int TmdbId { get; set; }
    public string Name { get; set; } = "";
    public DateOnly? FirstAirDate { get; set; }
    public string? Status { get; set; }
    public string? PosterPath { get; set; }
    public string? BackdropPath { get; set; }
    public List<string> Genres { get; set; } = [];
    public int? EpisodeRuntime { get; set; }
    public double? VoteAverage { get; set; }
    public string? Overview { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    public string? OriginalLanguage { get; set; }
    public List<string> Countries { get; set; } = [];
    /// <summary>TVmaze's id for the show (for air times), its channel there, and when it was last checked.</summary>
    public int? TvmazeId { get; set; }
    public string? AirNetwork { get; set; }
    public DateTimeOffset? TvmazeCheckedAt { get; set; }
    public List<string> Networks { get; set; } = [];
    public List<PersonCredit> Cast { get; set; } = [];
    public List<PersonCredit> Creators { get; set; } = [];
    public int MetaVersion { get; set; }

    /// <summary>When the episode list was last pulled. Null until the first full refresh.</summary>
    public DateTimeOffset? EpisodesUpdatedAt { get; set; }

    public bool IsOngoing => Status is "Returning Series" or "In Production" or "Planned" or "Pilot";
}

/// <summary>Which of an episode's dates SeenIt goes by.</summary>
public static class AirDates
{
    /// <summary>How much earlier TVmaze may be and still win. Further apart, the sources are about different things.</summary>
    public const int MaxEarlierDays = 7;

    /// <summary>
    /// The earlier of TMDB's and TVmaze's dates, when TVmaze's is up to a week earlier: a show streaming before
    /// it airs on TV is out when it streams. Otherwise TMDB's, which is what everything else follows.
    /// </summary>
    public static DateOnly? Effective(DateOnly? tmdb, DateOnly? tvmaze) =>
        tmdb is { } t && tvmaze is { } v && v < t && t.DayNumber - v.DayNumber <= MaxEarlierDays ? v : tmdb;
}

public class EpisodeMeta
{
    public int ShowTmdbId { get; set; }
    public int SeasonNumber { get; set; }
    public int EpisodeNumber { get; set; }
    public int? TmdbId { get; set; }
    public string? Name { get; set; }
    public string? Overview { get; set; }
    /// <summary>Exact air time from TVmaze (TMDB only has the day).</summary>
    public DateTimeOffset? AirStamp { get; set; }
    /// <summary>When it comes out: TMDB's date, or TVmaze's when that's a few days earlier (AirDates.Effective).</summary>
    public DateOnly? AirDate { get; set; }
    /// <summary>TMDB's own date. It follows the TV airing (Dexter: Resurrection on Showtime, Sundays).</summary>
    public DateOnly? TmdbAirDate { get; set; }
    /// <summary>TVmaze's date, for the channel it lists first: often a streaming service that has it earlier (Paramount+, Fridays).</summary>
    public DateOnly? TvmazeAirDate { get; set; }
    public int? Runtime { get; set; }
    public string? StillPath { get; set; }
    public double? VoteAverage { get; set; }
    /// <summary>TMDB's episode type: "finale", "mid_season", or "standard"; null until the show is next fetched.</summary>
    public string? EpisodeType { get; set; }
}

// ---------- Per-user tracking ----------

public class WatchEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }

    /// <summary>Movie or Episode only.</summary>
    public MediaType Type { get; set; }

    /// <summary>Movie id for movies, show id for episodes.</summary>
    public int TmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public DateTimeOffset WatchedAt { get; set; }
    public WatchSource Source { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The import that added this, so the import can be undone.</summary>
    public Guid? ImportJobId { get; set; }
}

public class WatchlistItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The import that added this, so the import can be undone.</summary>
    public Guid? ImportJobId { get; set; }
}

public class Rating
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    /// <summary>1–10, to one decimal place (8.1). Whole numbers unless the user rates in decimals.</summary>
    public double Value { get; set; }
    public DateTimeOffset RatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The import that added this, so the import can be undone.</summary>
    public Guid? ImportJobId { get; set; }
}

public class UserList
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public AppUser? User { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public bool IsPublic { get; set; }
    /// <summary>Not public, but friends (people who follow each other with the owner) can view it.</summary>
    public bool FriendsCanSee { get; set; }
    /// <summary>A ranking: shown numbered, in the owner's order.</summary>
    public bool Ranked { get; set; }
    /// <summary>Deleted, but restorable for a day (Undo); then removed for good. Hidden everywhere meanwhile.</summary>
    public DateTimeOffset? DeletedAt { get; set; }
    /// <summary>Smart list rules (SmartRules as JSON); its entries are worked out, not stored. Null for ordinary lists.</summary>
    public string? RulesJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The import that created this list (undoing the import removes it once it's empty).</summary>
    public Guid? ImportJobId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<UserListItem> Items { get; set; } = [];
}

/// <summary>Someone the owner shares a list with: they see it and can add, remove, reorder and annotate entries.</summary>
public class ListCollaborator
{
    public Guid ListId { get; set; }
    public Guid UserId { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class UserListItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ListId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public int Position { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The owner's note on this entry ("better than the book").</summary>
    public string? Note { get; set; }
    /// <summary>The import that added this, so the import can be undone.</summary>
    public Guid? ImportJobId { get; set; }
}

public class ImportJob
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public ImportKind Kind { get; set; }
    public ImportParts Parts { get; set; } = ImportParts.All;
    /// <summary>Only bring in what's dated on or after this day (in the user's time zone); null = everything.</summary>
    public DateOnly? Since { get; set; }
    public string FileName { get; set; } = "";
    public byte[]? Payload { get; set; }
    public ImportStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public int Total { get; set; }
    public int Processed { get; set; }
    public int Imported { get; set; }
    public int Skipped { get; set; }
    public int Failed { get; set; }
    public string? Message { get; set; }
    public List<string> Unmatched { get; set; } = [];
    public DateTimeOffset? UndoneAt { get; set; }
    /// <summary>JSON (ImportUndo): what the import changed in place, so undo can put it back.</summary>
    public string? UndoJson { get; set; }
    /// <summary>JSON (List&lt;ImportCheck&gt;): titles matched by name that have namesakes on TMDB, to confirm.
    /// Null for imports from before this existed; the import worker checks those once.</summary>
    public string? ChecksJson { get; set; }
    /// <summary>JSON (List&lt;PendingImport&gt;): unmatched titles with their rows, for matching them by hand later.</summary>
    public string? PendingJson { get; set; }
}

public class JellyfinEvent
{
    public long Id { get; set; }
    public Guid UserId { get; set; }
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? ItemName { get; set; }
    public string Outcome { get; set; } = "";
}

/// <summary>A show the user has paused or dropped. No row means "watching".</summary>
/// <summary>
/// Your choice of release alerts for one show, when it isn't left to the default (alerts while you're watching it or
/// have it on your watchlist, not once it's paused or dropped). On: alerts (and the calendar) even if you haven't
/// started it or dropped it. Off: neither. Kept apart from ShowState, whose row goes when a show is back to Watching.
/// </summary>
/// <summary>
/// How far through someone's movies (in one role) you were when Completionist last looked: what the Completionist badge
/// counts (Seen ≥ Total), so profiles don't need TMDB.
/// </summary>
public class PersonCompletion
{
    public Guid UserId { get; set; }
    public int PersonId { get; set; }
    public string Role { get; set; } = "";
    public string Name { get; set; } = "";
    public int Seen { get; set; }
    public int Total { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>When it was first found complete.</summary>
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>A movie night poll: friends vote on what to watch from a few titles; the owner closes it (or it closes at ClosesAt).</summary>
public class Poll
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid OwnerId { get; set; }
    public string? Title { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ClosesAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public List<PollOption> Options { get; set; } = [];
    public List<PollMember> Members { get; set; } = [];
    public List<PollVote> Votes { get; set; } = [];
}

public class PollOption
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid PollId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public int Position { get; set; }
}

/// <summary>Someone in a poll (the owner too): they can see it and vote.</summary>
public class PollMember
{
    public Guid PollId { get; set; }
    public Guid UserId { get; set; }
}

/// <summary>One "I'd watch this" for an option.</summary>
public class PollVote
{
    public Guid PollId { get; set; }
    public Guid UserId { get; set; }
    public Guid OptionId { get; set; }
}

public class ShowAlert
{
    public Guid UserId { get; set; }
    public int ShowTmdbId { get; set; }
    public bool On { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class ShowState
{
    public Guid UserId { get; set; }
    public int ShowTmdbId { get; set; }
    public ShowTrackStatus Status { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Going through a show again. While CompletedAt is null, progress and Up Next count only plays
/// from StartedAt on. It completes itself once every aired episode has been played again.
/// </summary>
public class ShowRewatch
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public int ShowTmdbId { get; set; }
    /// <summary>2 for the second time through, and so on.</summary>
    public int Number { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>What the user is watching right now (at most one per user).</summary>
public class CheckIn
{
    public Guid UserId { get; set; }
    /// <summary>Movie or Episode.</summary>
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset EndsAt { get; set; }
    /// <summary>Manual check-ins become a play at EndsAt; Jellyfin ones are scrobbled by the webhook.</summary>
    public WatchSource Source { get; set; }
    /// <summary>When the player last reported in. Jellyfin check-ins that go quiet stop counting as watching.</summary>
    public DateTimeOffset LastPingAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>When a Jellyfin player went on reporting "paused"; null while playing. A long pause stops counting as watching.</summary>
    public DateTimeOffset? PausedAt { get; set; }
}

/// <summary>A single-use sign-up link. Signing up with it makes the inviter and the new member follow each other.</summary>
public class Invite
{
    public string Code { get; set; } = "";
    public Guid CreatedById { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ExpiresAt { get; set; }
    public Guid? UsedById { get; set; }
    public DateTimeOffset? UsedAt { get; set; }
}

/// <summary>Someone asked to follow a person who approves followers first.</summary>
public class FollowRequest
{
    public Guid RequesterId { get; set; }
    public Guid TargetId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class Follow
{
    public Guid FollowerId { get; set; }
    public Guid FolloweeId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One thing a user did (tracking, ratings, watchlist, lists, imports, account changes), for the
/// admin page. Not tied to the user row, so the trail survives the account being deleted.
/// </summary>
public class ActivityEntry
{
    public long Id { get; set; }
    public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    public Guid UserId { get; set; }
    public string UserName { get; set; } = "";
    public ActivityKind Kind { get; set; }
    public WatchSource Source { get; set; }
    public MediaType? Type { get; set; }
    public int? TmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string? Detail { get; set; }
    /// <summary>What it takes to reverse it (UndoData as JSON), for the Recent actions page; null when it can't be.</summary>
    public string? UndoJson { get; set; }
    /// <summary>When it was undone from there.</summary>
    public DateTimeOffset? UndoneAt { get; set; }
}

/// <summary>A version of the app that started up here for the first time.</summary>
public class Deployment
{
    public int Id { get; set; }
    public string Version { get; set; } = "";
    public string Commit { get; set; } = "";
    public string? Subject { get; set; }
    public DateTimeOffset? BuiltAt { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A favorite movie or show. Rank orders them (Trakt's favorites have an order).</summary>
public class Favorite
{
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public int Rank { get; set; }
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The import that added this, so the import can be undone.</summary>
    public Guid? ImportJobId { get; set; }
}

/// <summary>A TMDB collection (franchise) and its movies, for franchise progress in stats.</summary>
public class CollectionMeta
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? PosterPath { get; set; }
    public List<CollectionPartMeta> Parts { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class CollectionPartMeta
{
    public int TmdbId { get; set; }
    public string Title { get; set; } = "";
    public DateOnly? ReleaseDate { get; set; }
    public string? PosterPath { get; set; }
}

/// <summary>A yearly target, e.g. 100 movies in 2027.</summary>
public class Goal
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public int Year { get; set; }
    public GoalKind Kind { get; set; }
    public int Target { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Pulls new diary entries from the user's public Letterboxd RSS feed every so often.</summary>
public class LetterboxdSync
{
    public Guid UserId { get; set; }
    public string Username { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastCheckedAt { get; set; }
    public DateTimeOffset? LastAddedAt { get; set; }
    public string? LastResult { get; set; }
    public bool LastFailed { get; set; }
    /// <summary>Feed entries already handled (newest last), so a play you delete here isn't brought back.</summary>
    public List<string> SeenGuids { get; set; } = [];
}

/// <summary>
/// A show's alternative episode order from TMDB (an "episode group": chronological, DVD, story
/// arcs...), cached. Parts are stored as JSON (<see cref="EpisodeOrderPart"/>).
/// </summary>
public class EpisodeOrder
{
    public string Id { get; set; } = "";
    public int ShowTmdbId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int Type { get; set; }
    public string PartsJson { get; set; } = "[]";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public record EpisodeOrderSlot(int Season, int Episode);
public record EpisodeOrderPart(string Name, List<EpisodeOrderSlot> Episodes);

/// <summary>The order a user is watching a show in. No row means TMDB's seasons.</summary>
public class ShowWatchOrder
{
    public Guid UserId { get; set; }
    public int ShowTmdbId { get; set; }
    public string OrderId { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>IMDb's own rating for a title, from its daily public ratings file (datasets.imdbws.com).</summary>
public class ImdbRating
{
    public string ImdbId { get; set; } = "";
    public double Rating { get; set; }
    public int Votes { get; set; }
}

/// <summary>Scores from other sites (Rotten Tomatoes, Metacritic, Letterboxd...) via MDBList, cached for a few days.</summary>
public class ExternalScoreCache
{
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public string Json { get; set; } = "[]";
    public DateTimeOffset FetchedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Small bits of server state (e.g. when the IMDb ratings were last loaded).</summary>
public class ServerState
{
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

/// <summary>A profile picture: a 256×256 JPEG, cropped and resized on upload.</summary>
public class UserAvatar
{
    public Guid UserId { get; set; }
    public byte[] Data { get; set; } = [];
}

/// <summary>"A new episode / movie you follow is out today", shown under the bell (and in the daily email).</summary>
public class Notification
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }          // Movie or Episode
    public int TmdbId { get; set; }              // movie, or the show for episodes
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string Title { get; set; } = "";
    public string? Detail { get; set; }          // "S02E05 · Episode name"
    public string? PosterPath { get; set; }
    public DateOnly Day { get; set; }            // release day
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ReadAt { get; set; }
    /// <summary>Set when a friend recommended this title (not a release): kept apart from release alerts.</summary>
    public Guid? RecommendationId { get; set; }
    /// <summary>Set when someone watched (or started) a title you recommended them: this is that recommendation.</summary>
    public Guid? WatchedRecommendationId { get; set; }
    /// <summary>Set for a movie night poll you're asked to (or that picked its winner): opens polls/{id}.</summary>
    public Guid? PollId { get; set; }
    /// <summary>Set for a new follower (or follow request): who it is.</summary>
    public Guid? FromUserId { get; set; }
    /// <summary>A possibly missed episode (AlertKind.MissedEpisode): when it would have finished, between the plays either side.</summary>
    public DateTimeOffset? MissedAt { get; set; }
    /// <summary>Which kind of alert this is; each kind has its own delivery setting (alert list, push, both, off).</summary>
    public AlertKind Kind { get; set; }
    /// <summary>When it went out as a push notification (or was skipped: no devices, too old). Null = not yet.</summary>
    public DateTimeOffset? PushedAt { get; set; }
}

/// <summary>Notifications waiting for the Android app, which collects them in the background (it isn't a browser,
/// so it can't get web push). One row per notification per app install.</summary>
public class AppPushMessage
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SubscriptionId { get; set; }
    public string PayloadJson { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A browser or installed web app (an iPhone Home Screen icon...) that gets alerts as push notifications.
/// The Android app registers here too, with an "app:" endpoint: its notifications go to AppPushMessage instead.</summary>
public class PushSubscription
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    /// <summary>The push service's URL for this device (Apple, Google, Mozilla...). Unique per device.</summary>
    public string Endpoint { get; set; } = "";
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
    public string? Device { get; set; }   // a short label from the browser, for the settings list
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastSentAt { get; set; }
}

/// <summary>A friend sent you a title to watch, with an optional note.</summary>
public class Recommendation
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FromId { get; set; }
    public Guid ToId { get; set; }
    public MediaType Type { get; set; }   // Movie or Show
    public int TmdbId { get; set; }
    public string? Note { get; set; }
    /// <summary>How strongly it's recommended, 1–10 (optional).</summary>
    public int? Weight { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The recipient cleared it from their inbox. The sender still sees it.</summary>
    public DateTimeOffset? DismissedAt { get; set; }
}

/// <summary>You follow an actor, director or writer: their new work goes on your calendar and alerts.</summary>
public class PersonFollow
{
    public Guid UserId { get; set; }
    public int PersonId { get; set; }
    public string Name { get; set; } = "";
    public string? ProfilePath { get; set; }
    public string? Department { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A followed person's upcoming movie or new show, from TMDB. Replaced each time the person is checked.</summary>
public class PersonUpcoming
{
    public int PersonId { get; set; }
    public MediaType Type { get; set; }   // Movie or Show
    public int TmdbId { get; set; }
    public string Title { get; set; } = "";
    public string? PosterPath { get; set; }
    /// <summary>Release (or premiere) day; null when announced without a date.</summary>
    public DateOnly? Date { get; set; }
    public string? Role { get; set; }
    public DateTimeOffset CheckedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>"Not interested": kept out of Discover, trending, "you might also like" and recommendations.</summary>
public class NotInterested
{
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Someone saved (liked) a public list; shows under Lists → Saved, and counts toward "popular".</summary>
public class ListLike
{
    public Guid UserId { get; set; }
    public Guid ListId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Something you own (disc, digital purchase, on your media server), separate from what you've watched.</summary>
public class LibraryItem
{
    /// <summary>One row per title, format and (for shows) season: a movie on DVD and on your server is two rows.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }   // Movie or Show
    public int TmdbId { get; set; }
    /// <summary>A show's season this copy is of; null for a movie or the whole show.</summary>
    public int? SeasonNumber { get; set; }
    public OwnedFormat Format { get; set; }
    /// <summary>Manual, or the media server that added it (Plex, Jellyfin).</summary>
    public WatchSource Source { get; set; } = WatchSource.Manual;
    public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    /// <summary>The import that added this, so the import can be undone.</summary>
    public Guid? ImportJobId { get; set; }
}

/// <summary>A "To rate" suggestion you waved away; it stays out of the row (rating it later is still fine).</summary>
/// <summary>One "which did you like more" vote between two movies you've seen (Movie ranking). The ranking is
/// worked out from all of them (MovieRankService).</summary>
public class MovieDuel
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public int WinnerTmdbId { get; set; }
    public int LoserTmdbId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class RateSkip
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A private note on a movie or show ("Recommended by Sam"). Only its owner sees it.</summary>
/// <summary>A written review (WrittenReviewDto): of a title, or with PlayId of one viewing of it (a diary entry).</summary>
public class WrittenReview
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    /// <summary>Movie, Show or Episode (an episode's TmdbId is its show's).</summary>
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    /// <summary>The play it's about (a diary entry); cleared if that play is deleted, the review stays.</summary>
    public Guid? PlayId { get; set; }
    public string Text { get; set; } = "";
    public bool Spoilers { get; set; }
    public ProfileVisibility Visibility { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public class TitleNote
{
    public Guid UserId { get; set; }
    public MediaType Type { get; set; }
    public int TmdbId { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public static class UserPrefsStore
{
    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web)
        { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    public static UserPrefs Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return UserPrefs.Default;
        try { return System.Text.Json.JsonSerializer.Deserialize<UserPrefs>(json, Json) ?? UserPrefs.Default; }
        catch (System.Text.Json.JsonException) { return UserPrefs.Default; }
    }
    public static string Write(UserPrefs p) => System.Text.Json.JsonSerializer.Serialize(p.Clean(), Json);
    public static UserPrefs Prefs(this AppUser u) => Read(u.PrefsJson);
}
