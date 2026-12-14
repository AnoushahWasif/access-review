namespace AccessReview.Core;

/// <summary>
/// The clock, plus calendar dates in the organisation's time zone. Moments are stored in UTC;
/// due dates, end dates and "today" are dates where the organisation is (REQUIREMENTS, times).
/// </summary>
public sealed class OrgCalendar(TimeZoneInfo zone, TimeProvider time)
{
    public TimeZoneInfo Zone { get; } = zone;

    public DateTimeOffset Now => time.GetUtcNow();

    public DateOnly Today => DateOf(Now);

    public DateOnly DateOf(DateTimeOffset at) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, Zone).DateTime);

    /// <summary>
    /// The zone for an IANA id such as "Asia/Karachi", or UTC when none is set. Null for an id
    /// that isn't a known IANA zone, Windows names included, so one setting means the same on every host.
    /// </summary>
    public static TimeZoneInfo? FindZone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return TimeZoneInfo.Utc;
        }
        return TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone) && zone.HasIanaId ? zone : null;
    }
}
