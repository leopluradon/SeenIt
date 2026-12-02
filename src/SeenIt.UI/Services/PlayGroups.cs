using SeenIt.Contracts;

namespace SeenIt.UI.Services;

/// <summary>Plays for Recently watched and Friends' activity, newest first; with grouping on, episodes of one show
/// watched in a row (by the same person) become one entry: "S01E01–E06 · 6 episodes".</summary>
public sealed record PlayGroup(IReadOnlyList<HistoryEntry> Plays, UserCard? Who = null)
{
    /// <summary>The newest play: its image, time and link stand for the group.</summary>
    public HistoryEntry Latest => Plays[0];
    public int Count => Plays.Count;
    public bool Grouped => Plays.Count > 1;

    /// <summary>Premiere/finale: a group shows the one in it (a finale over a premiere if it has both).</summary>
    public EpisodeMark Mark => Plays.Select(p => p.Mark).Where(m => m != EpisodeMark.None)
        .OrderByDescending(m => m is EpisodeMark.SeriesFinale or EpisodeMark.SeasonFinale).FirstOrDefault();

    /// <summary>"S01E06", or for a group "S01E01–E06" (or "S01E09–S02E02" across seasons), oldest to newest.</summary>
    public string Episodes()
    {
        if (Latest.Type != MediaType.Episode) return "";
        if (!Grouped) return Fmt.Ep(Latest.SeasonNumber, Latest.EpisodeNumber);
        var sorted = Plays.OrderBy(p => p.SeasonNumber).ThenBy(p => p.EpisodeNumber).ToList();
        var (a, b) = (sorted[0], sorted[^1]);
        if (a.SeasonNumber == b.SeasonNumber && a.EpisodeNumber == b.EpisodeNumber) return Fmt.Ep(a.SeasonNumber, a.EpisodeNumber);
        var end = a.SeasonNumber == b.SeasonNumber && Fmt.Prefs.EpisodeStyle == EpisodeStyle.Code
            ? $"E{b.EpisodeNumber:00}" : Fmt.Ep(b.SeasonNumber, b.EpisodeNumber);
        return $"{Fmt.Ep(a.SeasonNumber, a.EpisodeNumber)}–{end}";
    }

    public static List<PlayGroup> Make(IEnumerable<(HistoryEntry Play, UserCard? Who)> plays, bool group, int take)
    {
        var groups = new List<PlayGroup>();
        foreach (var (play, who) in plays)
        {
            var last = groups.Count > 0 ? groups[^1] : null;
            if (group && last is not null && play.Type == MediaType.Episode && last.Latest.Type == MediaType.Episode
                && last.Latest.TmdbId == play.TmdbId && last.Who?.UserName == who?.UserName)
                groups[^1] = last with { Plays = [.. last.Plays, play] };
            else
            {
                if (groups.Count == take) break;
                groups.Add(new PlayGroup([play], who));
            }
        }
        return groups;
    }
}
