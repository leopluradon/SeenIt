using Microsoft.EntityFrameworkCore;
using SeenIt.Contracts;
using SeenIt.Server.Data;

namespace SeenIt.Server.Services;

/// <summary>"pokeguy followed you" (or asked to): an alert for the person followed, one per follower. Following again
/// (after an unfollow) brings the same alert back to the top as unread rather than adding another, without a second push.</summary>
public static class FollowAlerts
{
    public static async Task AddAsync(AppDbContext db, LiveHub live, Guid follower, string followeeName, bool requested, CancellationToken ct)
    {
        var to = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.NormalizedUserName == followeeName.Trim().ToUpperInvariant(), ct);
        var from = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == follower, ct);
        if (to is null || from is null || to.Id == follower) return;

        var name = from.DisplayName ?? from.UserName;
        var title = requested ? $"{name} asked to follow you" : $"{name} followed you";
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, ReviewService.Zone(to.TimeZone)).DateTime);
        var existing = await db.Notifications.FirstOrDefaultAsync(n => n.UserId == to.Id && n.FromUserId == follower, ct);
        if (existing is null)
            db.Notifications.Add(new Notification
            {
                UserId = to.Id, FromUserId = follower, Kind = AlertKind.Follower, Type = MediaType.Movie, TmdbId = 0,
                Title = title, Detail = requested ? "Approve or decline in Friends" : null, Day = day,
            });
        else
        {
            existing.Title = title;
            existing.Detail = requested ? "Approve or decline in Friends" : null;
            existing.Day = day;
            existing.CreatedAt = DateTimeOffset.UtcNow;
            existing.ReadAt = null;
        }
        await db.SaveChangesAsync(ct);
        live.Notify(to.Id);
    }
}
