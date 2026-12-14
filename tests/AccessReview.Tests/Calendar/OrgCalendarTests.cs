using AccessReview.Core;
using AccessReview.Tests.Auth;

namespace AccessReview.Tests.Calendar;

public sealed class OrgCalendarTests
{
    private static OrgCalendar At(string zone, DateTimeOffset now) =>
        new(OrgCalendar.FindZone(zone)!, new TestClock(now));

    [Fact]
    public void TodayIsTheDateWhereTheOrganisationIs()
    {
        // 21:00 UTC on 4 Dec: 02:00 on 5 Dec in Karachi, 13:00 on 4 Dec in Los Angeles.
        var now = new DateTimeOffset(2026, 12, 4, 21, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 12, 5), At("Asia/Karachi", now).Today);
        Assert.Equal(new DateOnly(2026, 12, 4), At("America/Los_Angeles", now).Today);
        Assert.Equal(new DateOnly(2026, 12, 4), At("", now).Today);
    }

    [Fact]
    public void DaylightSavingIsFollowed()
    {
        // 07:30 UTC is 23:30 the day before in Los Angeles in winter (UTC-8), 00:30 in summer (UTC-7).
        var calendar = At("America/Los_Angeles", DateTimeOffset.UnixEpoch);

        Assert.Equal(new DateOnly(2026, 1, 14), calendar.DateOf(new DateTimeOffset(2026, 1, 15, 7, 30, 0, TimeSpan.Zero)));
        Assert.Equal(new DateOnly(2026, 7, 15), calendar.DateOf(new DateTimeOffset(2026, 7, 15, 7, 30, 0, TimeSpan.Zero)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void NoSettingMeansUtc(string? id) => Assert.Equal(TimeZoneInfo.Utc, OrgCalendar.FindZone(id));

    [Theory]
    [InlineData("Asia/Karachi")]
    [InlineData("Europe/London")]
    [InlineData("Etc/UTC")]
    public void IanaZonesAreFound(string id) => Assert.Equal(id, OrgCalendar.FindZone(id)?.Id);

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("Pakistan Standard Time")]
    [InlineData("UTC+5")]
    [InlineData("../../etc/passwd")]
    public void AnythingElseIsRefused(string id) => Assert.Null(OrgCalendar.FindZone(id));
}
