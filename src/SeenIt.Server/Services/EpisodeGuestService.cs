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
/// matched to a TMDB person by name so it links to their page; someone TMDB doesn't know keeps TVmaze's photo and a
/// negative id (their TVmaze id), which the page shows without a link. Anyone TMDB already lists is left out.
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
        var matched = await Task.WhenAll(extra.Select(g => MatchAsync(g.Person.Name, ct)));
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

    // One TMDB search per name, cached for a week: an actor with exactly this name (the most popular one if several).
    private static readonly SemaphoreSlim Searches = new(4);
    private async Task<TmdbSearchPerson?> MatchAsync(string name, CancellationToken ct)
    {
        var key = $"tmdb-person-by-name:{Key(name)}";
        if (cache.TryGetValue(key, out TmdbSearchPerson? hit)) return hit;
        await Searches.WaitAsync(ct);
        try
        {
            var page = await tmdb.SearchPersonAsync(name, 1, ct);
            var same = (page?.Results ?? []).Where(p => Key(p.Name) == Key(name)).ToList();
            var person = same.FirstOrDefault(p => p.KnownForDepartment == "Acting") ?? same.FirstOrDefault();
            cache.Set(key, person, TimeSpan.FromDays(7));
            return person;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { return null; }
        finally { Searches.Release(); }
    }

    /// <summary>A name for comparing: lowercase, no accents or punctuation ("Nate' Jones" = "Nate Jones").</summary>
    private static string Key(string name)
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
