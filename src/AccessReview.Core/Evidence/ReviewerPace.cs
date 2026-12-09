namespace AccessReview.Core.Evidence;

/// <summary>
/// How fast one reviewer decided (R3). The point is to let an auditor spot a rubber stamp: 200
/// decisions in 40 seconds can't have been read.
/// </summary>
public sealed record ReviewerPace(int Decisions, DateTimeOffset? First, DateTimeOffset? Last, TimeSpan? ShortestGap, int MostInOneMinute)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    public static ReviewerPace From(IEnumerable<DateTimeOffset> decidedAt)
    {
        var times = decidedAt.Order().ToList();
        TimeSpan? shortest = null;
        var most = 0;
        var start = 0;
        for (var i = 0; i < times.Count; i++)
        {
            if (i > 0 && (shortest is null || times[i] - times[i - 1] < shortest))
            {
                shortest = times[i] - times[i - 1];
            }
            // A sliding window, so a burst across a clock minute isn't split in two.
            while (times[i] - times[start] >= Window)
            {
                start++;
            }
            most = Math.Max(most, i - start + 1);
        }
        return times.Count == 0
            ? new ReviewerPace(0, null, null, null, 0)
            : new ReviewerPace(times.Count, times[0], times[^1], shortest, most);
    }
}
