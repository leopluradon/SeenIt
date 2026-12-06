using SeenIt.Server.Services;
using SeenIt.Server.Tmdb;

namespace SeenIt.Tests;

/// <summary>A TVmaze guest is linked to a TMDB person only when it's surely the same one.</summary>
public class EpisodeGuestTests
{
    private const int Atlanta = 65495, Other = 1396;

    private static TmdbPerson Person(string? birthday, params int[] shows) => new(1, "Nate Jones", null, birthday, null, null, null, "Acting",
        new TmdbPersonCredits([.. shows.Select(s => new TmdbPersonCredit(s, "tv", null, "Show", null, null, null, null, null, 1, null, null, null))], []), null);
    private static TvmazeService.TvmazePerson Guest(string? birthday, string? gender = null) => new(9, "Nate' Jones", null, birthday, gender);
    private static TmdbPerson Actor(int gender, params string[] titles) => new(2, "Naté Jones", null, null, null, null, null, "Acting",
        new TmdbPersonCredits([.. titles.Select(t => new TmdbPersonCredit(7, "tv", null, t, null, null, null, null, null, 1, null, null, null))], []), null, gender);

    [Fact]
    public void Same_birthday_is_the_same_person() =>
        Assert.True(EpisodeGuestService.Confirmed(Person("1990-04-02"), Guest("1990-04-02"), Atlanta));

    [Fact]
    public void A_different_birthday_is_someone_else_even_with_a_credit_on_the_show() =>
        Assert.False(EpisodeGuestService.Confirmed(Person("1971-01-01", Atlanta), Guest("1990-04-02"), Atlanta));

    [Fact]
    public void Without_birthdays_a_credit_on_this_show_decides()
    {
        Assert.True(EpisodeGuestService.Confirmed(Person(null, Atlanta), Guest(null), Atlanta));
        Assert.True(EpisodeGuestService.Confirmed(Person("1990-04-02", Atlanta), Guest(null), Atlanta));
        Assert.False(EpisodeGuestService.Confirmed(Person(null, Other), Guest(null), Atlanta));   // same name, other shows: not sure, so no link
    }

    [Fact]
    public void Namesakes_are_told_apart_by_other_work_and_gender()
    {
        var shows = new HashSet<string> { EpisodeGuestService.Key("Abbott Elementary") };
        Assert.True(EpisodeGuestService.SharesTitle(Actor(1, "Abbott Elementary", "The Vince Staples Show"), shows));
        Assert.False(EpisodeGuestService.SharesTitle(Actor(2, "Lights, Camera, Wichita!"), shows));
        Assert.True(EpisodeGuestService.Excluded(Actor(2), Guest(null, "Female")));    // she isn't the man by that name
        Assert.False(EpisodeGuestService.Excluded(Actor(0), Guest(null, "Female")));   // TMDB doesn't say: not ruled out
        Assert.True(EpisodeGuestService.Excluded(Person("1971-01-01"), Guest("1990-04-02")));
    }
}
