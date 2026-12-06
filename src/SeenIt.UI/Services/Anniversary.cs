namespace SeenIt.UI.Services;

/// <summary>A member's SeenIt anniversary: the day of the year they joined, from the first year on.</summary>
public static class Anniversary
{
    /// <summary>How many years today, or null when today isn't their anniversary (Feb 29 joiners: Feb 28 in other years).</summary>
    public static int? YearsToday(DateTimeOffset joined)
    {
        var j = joined.ToLocalTime().Date;
        var today = DateTime.Today;
        var years = today.Year - j.Year;
        if (years < 1) return null;
        var day = j.Month == 2 && j.Day == 29 && !DateTime.IsLeapYear(today.Year) ? 28 : j.Day;
        return today.Month == j.Month && today.Day == day ? years : null;
    }
}
