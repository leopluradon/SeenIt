using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SeenIt.Contracts;
using SeenIt.Server.Data;
using SeenIt.Server.Tmdb;

namespace SeenIt.Server.Services;

/// <summary>
/// Guest stars TMDB is missing for an episode, from TVmaze (TMDB's list is often short, sometimes empty). Each is
/// linked to a TMDB person with exactly that name only when it's surely them: the same birthday, a credit on this
/// show, another show both TVmaze and TMDB credit them in, or (failing those) the only actor by that name; a
/// different birthday rules someone out. When several namesakes remain and nothing tells them apart, the guest keeps
/// TVmaze's photo and a negative id (their TVmaze id), which the page shows without a link: no link beats a link to
/// the wrong actor. Anyone TMDB already lists is left out.
/// </summary>
public class EpisodeGuestService(AppDbContext db, TmdbClient tmdb, TvmazeService tvmaze, IMemoryCache cache, ILogger<EpisodeGuestService> log)
{
    private const int MaxGuests = 40;

    public async Task<List<CastMember>> MoreGuestsAsync(int showId, int season, int episode, CancellationToken ct)
    {
        var show = await db.Shows.FirstOrDefaultAsync(s => s.TmdbId == showId, ct);
        if (show is null) return [];
        List<TvmazeService.TvmazeGuest> guests;
        try { guests = await tvmaze.GuestCastAsync(show, season, episode, ct); }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            log.LogInformation("TVmaze guest cast for {Show} S{Season}E{Episode} failed: {Message}", show.Name, season, episode, ex.Message);
            return [];
        }
        if (guests.Count == 0) return [];

        // Who TMDB already has for this episode (guests and regulars), by id and by name.
        var ep = await tmdb.GetEpisodeAsync(showId, season, episode, ct);
        var known = (ep?.GuestStars ?? []).Concat(ep?.Credits?.Cast ?? []).ToList();
        var knownIds = known.Select(c => c.Id).ToHashSet();
        var knownNames = known.Select(c => Key(c.Name)).ToHashSet();

        var extra = guests.Where(g => !knownNames.Contains(Key(g.Person.Name))).DistinctBy(g => g.Person.Id).Take(MaxGuests).ToList();
        var matched = await Task.WhenAll(extra.Select(g => MatchAsync(g.Person, showId, ct)));
        var result = new List<CastMember>();
        for (var i = 0; i < extra.Count; i++)
        {
            var g = extra[i];
            if (matched[i] is { } p)
            {
                if (!knownIds.Add(p.Id)) continue;   // TMDB had them under another spelling
                result.Add(new CastMember(p.Id, p.Name, g.Character?.Name, p.ProfilePath ?? g.Person.Image?.Medium));
            }
            else result.Add(new CastMember(-g.Person.Id, g.Person.Name, g.Character?.Name, g.Person.Image?.Medium));
        }
        return result;
    }

    // Who on TMDB this TVmaze person is, if that can be told; cached for a week per person and show.
    private static readonly SemaphoreSlim Lookups = new(4);
    private async Task<TmdbPerson?> MatchAsync(TvmazeService.TvmazePerson who, int showId, CancellationToken ct)
    {
        var key = $"tvmaze-person-on-tmdb:{who.Id}:{showId}";
        if (cache.TryGetValue(key, out TmdbPerson? hit)) return hit;
        await Lookups.WaitAsync(ct);
        try
        {
            var page = await tmdb.SearchPersonAsync(who.Name, 1, ct);
            var namesakes = (page?.Results ?? []).Where(p => Key(p.Name) == Key(who.Name)).Take(8).ToList();
            var people = new List<TmdbPerson>();
            foreach (var c in namesakes)
                if (await tmdb.GetPersonAsync(c.Id, ct) is { } person && !Excluded(person, who)) people.Add(person);

            var found = people.FirstOrDefault(p => Confirmed(p, who, showId));
            if (found is null && people.Count > 1)
            {
                // Tell namesakes apart by their other work: a show TVmaze also credits this person in.
                var theirShows = (await tvmaze.PersonShowsAsync(who.Id, ct)).Select(Key).ToHashSet();
                found = people.FirstOrDefault(p => SharesTitle(p, theirShows));
            }
            found ??= OnlyActor(people, namesakes);
            cache.Set(key, found, TimeSpan.FromDays(7));
            return found;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return null; }
        finally { Lookups.Release(); }
    }

    /// <summary>Not them: born on another day, or (when both say) another gender.</summary>
    public static bool Excluded(TmdbPerson person, TvmazeService.TvmazePerson who) =>
        (who.Birthday is { Length: > 0 } b && person.Birthday is { Length: > 0 } pb && b != pb)
        || (Gender(who.Gender) is { } g && person.Gender is 1 or 2 && person.Gender != g);

    private static int? Gender(string? g) => g switch { "Female" => 1, "Male" => 2, _ => null };

    /// <summary>Surely them: born the same day, or credited on this very show.</summary>
    public static bool Confirmed(TmdbPerson person, TvmazeService.TvmazePerson who, int showId)
    {
        if (who.Birthday is { Length: > 0 } b && person.Birthday is { Length: > 0 } pb) return b == pb;
        var credits = (person.CombinedCredits?.Cast ?? []).Concat(person.CombinedCredits?.Crew ?? []);
        return credits.Any(c => c.MediaType == "tv" && c.Id == showId);
    }

    /// <summary>They have a role in a title TVmaze also credits this person in (names compared loosely).</summary>
    public static bool SharesTitle(TmdbPerson person, IReadOnlySet<string> theirShows) =>
        theirShows.Count > 0 && (person.CombinedCredits?.Cast ?? []).Concat(person.CombinedCredits?.Crew ?? [])
            .Any(c => (c.Name ?? c.Title) is { } t && theirShows.Contains(Key(t)));

    /// <summary>The one actor by that name, when nothing else ruled them in or out.</summary>
    private static TmdbPerson? OnlyActor(List<TmdbPerson> people, List<TmdbSearchPerson> namesakes) =>
        people.Count == 1 && namesakes.Count == 1 && people[0].KnownForDepartment == "Acting" ? people[0] : null;

    /// <summary>A name for comparing: lowercase, no accents or punctuation ("Nate' Jones" = "Nate Jones").</summary>
    public static string Key(string name)
    {
        var sb = new StringBuilder();
        foreach (var ch in name.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (char.IsWhiteSpace(ch) && sb.Length > 0 && sb[^1] != ' ') sb.Append(' ');
        }
        return sb.ToString().Trim();
    }
}
