using System.Text.Json;
using System.Text.Json.Serialization;

namespace SeenIt.Server.Tmdb;

// Raw TMDB v3 response shapes. Deserialized with snake_case naming, so property names map directly.

public record TmdbPage<T>(int Page, List<T> Results, int TotalPages, int TotalResults);

/// <summary>Multi-shape search/list item: movies use Title/ReleaseDate, shows use Name/FirstAirDate.</summary>
public record TmdbListItem(
    int Id,
    string? MediaType,
    string? Title,
    string? Name,
    string? ReleaseDate,
    string? FirstAirDate,
    string? PosterPath,
    string? BackdropPath,
    double? VoteAverage,
    string? Overview,
    string? OriginalTitle = null,
    string? OriginalName = null,
    double? Popularity = null,
    string? ProfilePath = null,          // people, in search/multi
    string? KnownForDepartment = null);

public record TmdbSearchPerson(int Id, string Name, string? ProfilePath, string? KnownForDepartment, List<TmdbListItem>? KnownFor);

public record TmdbGenre(int Id, string Name);
public record TmdbGenres(List<TmdbGenre>? Genres);
public record TmdbRole(string? Character, int EpisodeCount);
/// <summary>Movie credits carry Character; TV aggregate credits carry Roles instead.</summary>
public record TmdbCast(int Id, string Name, string? Character, string? ProfilePath, int Order, List<TmdbRole>? Roles, int? TotalEpisodeCount = null)
{
    public string? AnyCharacter => Character ?? Roles?.FirstOrDefault()?.Character;
}
/// <summary>Movie and episode credits carry Job; a show's aggregate credits carry Jobs, each with how many episodes.</summary>
public record TmdbCrew(int Id, string Name, string Job, string? Department, string? ProfilePath, List<TmdbCrewJob>? Jobs = null);
public record TmdbCrewJob(string? Job, int EpisodeCount);
public record TmdbCredits(List<TmdbCast>? Cast, List<TmdbCrew>? Crew);
public record TmdbVideo(string Key, string Name, string Site, string Type, bool Official);
public record TmdbVideos(List<TmdbVideo>? Results);
public record TmdbRecommendations(List<TmdbListItem>? Results);

public record TmdbMovie(
    int Id,
    string Title,
    string? Tagline,
    string? Overview,
    string? ReleaseDate,
    int? Runtime,
    List<TmdbGenre>? Genres,
    string? PosterPath,
    string? BackdropPath,
    double? VoteAverage,
    int? VoteCount,
    string? ImdbId,
    string? Status,
    TmdbCredits? Credits,
    TmdbVideos? Videos,
    TmdbRecommendations? Recommendations,
    string? OriginalLanguage = null,
    List<TmdbCountry>? ProductionCountries = null,
    List<TmdbCompany>? ProductionCompanies = null,
    TmdbCollectionRef? BelongsToCollection = null,
    TmdbReleaseDates? ReleaseDates = null);

/// <summary>/movie/{id}?append_to_response=release_dates: each country's releases (type 3 theatrical, 4 digital…).</summary>
public record TmdbReleaseDates(List<TmdbReleaseCountry>? Results);
public record TmdbReleaseCountry([property: System.Text.Json.Serialization.JsonPropertyName("iso_3166_1")] string? Iso31661, List<TmdbRelease>? ReleaseDates);
public record TmdbRelease(string? ReleaseDate, int Type, string? Certification);

public record TmdbCollectionRef(int Id, string Name, string? PosterPath, string? BackdropPath);
public record TmdbCollection(int Id, string Name, string? PosterPath, string? BackdropPath, List<TmdbListItem>? Parts);

public record TmdbNetwork(int Id, string Name);
public record TmdbCountry([property: System.Text.Json.Serialization.JsonPropertyName("iso_3166_1")] string? Iso31661, string Name);
public record TmdbCompany(int Id, string Name);
public record TmdbCreator(int Id, string Name, string? ProfilePath);

public record TmdbSeasonSummary(int SeasonNumber, string? Name, int EpisodeCount, string? AirDate, string? PosterPath);

public record TmdbEpisodeRef(int Id, int SeasonNumber, int EpisodeNumber, string? Name, string? AirDate);

public record TmdbShow(
    int Id,
    string Name,
    string? Tagline,
    string? Overview,
    string? FirstAirDate,
    string? LastAirDate,
    string? Status,
    List<TmdbNetwork>? Networks,
    List<TmdbGenre>? Genres,
    List<int>? EpisodeRunTime,
    string? PosterPath,
    string? BackdropPath,
    double? VoteAverage,
    int? VoteCount,
    int NumberOfSeasons,
    int NumberOfEpisodes,
    List<TmdbSeasonSummary>? Seasons,
    TmdbEpisodeRef? NextEpisodeToAir,
    TmdbEpisodeRef? LastEpisodeToAir,
    TmdbCredits? AggregateCredits,
    TmdbCredits? Credits,
    TmdbVideos? Videos,
    TmdbRecommendations? Recommendations,
    string? OriginalLanguage = null,
    List<string>? OriginCountry = null,
    List<TmdbCreator>? CreatedBy = null)
{
    /// <summary>"season/N" blocks pulled in via append_to_response.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

public record TmdbEpisode(
    int Id,
    int SeasonNumber,
    int EpisodeNumber,
    string? Name,
    string? Overview,
    string? AirDate,
    int? Runtime,
    string? StillPath,
    double? VoteAverage,
    string? EpisodeType = null);   // "standard", "finale" or "mid_season"

public record TmdbEpisodeDetail(
    int Id,
    int SeasonNumber,
    int EpisodeNumber,
    string? Name,
    string? Overview,
    string? AirDate,
    int? Runtime,
    string? StillPath,
    double? VoteAverage,
    int? VoteCount,
    List<TmdbCast>? GuestStars,
    List<TmdbCrew>? Crew,
    TmdbCredits? Credits = null);

// ----- People -----

public record TmdbPersonCredit(
    int Id,
    string? MediaType,
    string? Title,
    string? Name,
    string? ReleaseDate,
    string? FirstAirDate,
    string? Character,
    string? Job,
    string? Department,
    int? EpisodeCount,
    string? PosterPath,
    int? VoteCount,
    string? CreditId,
    List<int>? GenreIds = null);

public record TmdbPersonCredits(List<TmdbPersonCredit>? Cast, List<TmdbPersonCredit>? Crew);
public record TmdbExternalIds(string? ImdbId, int? TvdbId = null, string? WikidataId = null);

public record TmdbPerson(
    int Id,
    string Name,
    string? Biography,
    string? Birthday,
    string? Deathday,
    string? PlaceOfBirth,
    string? ProfilePath,
    string? KnownForDepartment,
    TmdbPersonCredits? CombinedCredits,
    TmdbExternalIds? ExternalIds,
    int? Gender = null);   // 1 female, 2 male, 0/3 unknown or other

/// <summary>/credit/{id}: for a TV credit, the specific episodes (guest roles) and seasons it covers.</summary>
public record TmdbCreditMedia(List<TmdbEpisodeRef>? Episodes, List<TmdbSeasonSummary>? Seasons);
public record TmdbCreditDetail(string? Id, string? MediaType, TmdbCreditMedia? Media);

public record TmdbSeason(int Id, int SeasonNumber, string? Name, string? Overview, string? PosterPath, string? AirDate, List<TmdbEpisode>? Episodes, double? VoteAverage = null);

/// <summary>/tv/{id}/episode_groups: a show's alternative orders (chronological, DVD, story arcs...).</summary>
public record TmdbEpisodeGroups(List<TmdbEpisodeGroupSummary>? Results);
public record TmdbEpisodeGroupSummary(string Id, string Name, string? Description, int Type, int EpisodeCount, int GroupCount);
/// <summary>/tv/episode_group/{id}: the parts of an order and their episodes.</summary>
public record TmdbEpisodeGroup(string Id, string Name, string? Description, int Type, List<TmdbEpisodeGroupPart>? Groups);
public record TmdbEpisodeGroupPart(string Id, string Name, int Order, List<TmdbEpisodeGroupEpisode>? Episodes);
public record TmdbEpisodeGroupEpisode(int Id, int ShowId, int SeasonNumber, int EpisodeNumber, string? Name, int Order);

public record TmdbFindEpisode(int Id, int ShowId, int SeasonNumber, int EpisodeNumber, string? Name);

public record TmdbFindResult(
    List<TmdbListItem>? MovieResults,
    List<TmdbListItem>? TvResults,
    List<TmdbFindEpisode>? TvEpisodeResults,
    List<TmdbSearchPerson>? PersonResults = null);

public static class TmdbDates
{
    public static DateOnly? Parse(string? s) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", out var d) ? d : null;
}

public record TmdbProvidersResult(Dictionary<string, TmdbRegionProviders>? Results);
public record TmdbRegionProviders(string? Link, List<TmdbProvider>? Flatrate, List<TmdbProvider>? Free, List<TmdbProvider>? Ads, List<TmdbProvider>? Rent, List<TmdbProvider>? Buy);
public record TmdbProvider(int ProviderId, string ProviderName, string? LogoPath, int DisplayPriority);
public record TmdbRegions(List<TmdbRegionEntry>? Results);
public record TmdbProviderList(List<TmdbProvider>? Results);
public record TmdbRegionEntry([property: JsonPropertyName("iso_3166_1")] string Iso31661, string EnglishName);

/// <summary>Just enough of a movie, show or person to show as a search suggestion (no appended credits).</summary>
public record TmdbBasic(int Id, string? Title, string? Name, string? ReleaseDate, string? FirstAirDate, string? PosterPath,
    string? ProfilePath, string? KnownForDepartment, double? Popularity);
