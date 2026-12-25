namespace VertexAutoTrade.NewsMacro;

/// <summary>
/// The one list of scheduled US releases that move crypto. Sources: federalreserve.gov
/// (FOMC calendar) and bls.gov/schedule/2027 (CPI, Employment Situation), read 25 Dec 2026.
/// 2027 has seven rate decisions: the 26-27 October meeting takes none and December has no meeting.
/// Add the 2028 dates before <see cref="LastUtc"/>; the Engine warns 30 days ahead.
/// </summary>
public static class MacroSchedule
{
    private static readonly (string Name, int Hour, int Minute, int Before, int After, string[] Days)[] Source =
    {
        ("FOMC", 14, 0, 45, 60, new[]
        {
            "2026-12-09",
            "2027-01-27", "2027-03-17", "2027-04-28", "2027-06-09", "2027-07-28", "2027-09-15", "2027-11-17",
        }),
        ("CPI", 8, 30, 20, 30, new[]
        {
            "2026-12-10",
            "2027-01-13", "2027-02-11", "2027-03-10", "2027-04-13", "2027-05-12", "2027-06-10",
            "2027-07-14", "2027-08-11", "2027-09-14", "2027-10-14", "2027-11-10", "2027-12-10",
        }),
        ("NFP", 8, 30, 20, 30, new[]
        {
            "2026-12-04",
            "2027-01-08", "2027-02-05", "2027-03-05", "2027-04-02", "2027-05-07", "2027-06-04",
            "2027-07-02", "2027-08-06", "2027-09-03", "2027-10-08", "2027-11-05", "2027-12-03",
        }),
    };

    public static IReadOnlyList<MacroEventWindow> All { get; } = Source
        .SelectMany(s => s.Days.Select(d => new MacroEventWindow
        {
            Name = s.Name,
            Utc = EasternToUtc(DateTime.ParseExact(d, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                .AddHours(s.Hour).AddMinutes(s.Minute)),
            MinutesBefore = s.Before, MinutesAfter = s.After,
        }))
        .OrderBy(e => e.Utc).ToList();

    public static DateTime LastUtc => All[^1].Utc;

    public static IEnumerable<MacroEventWindow> Upcoming(DateTime utcNow) => All.Where(e => e.Utc.AddMinutes(e.MinutesAfter) >= utcNow);

    /// <summary>US Eastern to UTC. Daylight time runs from the second Sunday of March to the first Sunday of November.</summary>
    public static DateTime EasternToUtc(DateTime et)
    {
        var start = Sunday(et.Year, 3, 2).AddHours(2);
        var end = Sunday(et.Year, 11, 1).AddHours(2);
        return DateTime.SpecifyKind(et.AddHours(et >= start && et < end ? 4 : 5), DateTimeKind.Utc);

        static DateTime Sunday(int y, int m, int nth)
        {
            var d = new DateTime(y, m, 1);
            return d.AddDays((7 - (int)d.DayOfWeek) % 7 + 7 * (nth - 1));
        }
    }
}
