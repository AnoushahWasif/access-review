using AccessReview.Core.Evidence;

namespace AccessReview.Tests.Evidence;

public sealed class ReviewerPaceTests
{
    private static readonly DateTimeOffset Ten = new(2027, 1, 14, 10, 0, 0, TimeSpan.Zero);

    private static IEnumerable<DateTimeOffset> Seconds(params double[] offsets) => offsets.Select(s => Ten.AddSeconds(s));

    [Fact]
    public void ThirtyDecisionsAcrossAClockMinuteCountAsThirty()
    {
        // 10:00:50 to 10:01:19, one a second.
        var pace = ReviewerPace.From(Enumerable.Range(50, 30).Select(s => Ten.AddSeconds(s)));

        Assert.Equal((30, 30, TimeSpan.FromSeconds(1)), (pace.Decisions, pace.MostInOneMinute, pace.ShortestGap));
        Assert.Equal((Ten.AddSeconds(50), Ten.AddSeconds(79)), (pace.First, pace.Last));
    }

    [Fact]
    public void ACarefulReviewerHasOneAMinute()
    {
        var pace = ReviewerPace.From(Seconds(0, 60, 120, 300));

        Assert.Equal((4, 1, TimeSpan.FromMinutes(1)), (pace.Decisions, pace.MostInOneMinute, pace.ShortestGap));
    }

    [Fact]
    public void ABulkKeepIsManyAtTheSameMoment()
    {
        var pace = ReviewerPace.From(Seconds(0, 0, 0, 90));

        Assert.Equal((3, TimeSpan.Zero), (pace.MostInOneMinute, pace.ShortestGap));
    }

    [Fact]
    public void TheOrderTheyArriveInDoesntMatter()
    {
        Assert.Equal(ReviewerPace.From(Seconds(0, 10, 59.9, 61)), ReviewerPace.From(Seconds(61, 0, 59.9, 10)));
        Assert.Equal(3, ReviewerPace.From(Seconds(61, 0, 59.9, 10)).MostInOneMinute);
    }

    [Fact]
    public void OneOrNoDecisionsHaveNoGap()
    {
        Assert.Equal(new ReviewerPace(0, null, null, null, 0), ReviewerPace.From([]));
        Assert.Equal(new ReviewerPace(1, Ten, Ten, null, 1), ReviewerPace.From([Ten]));
    }
}
