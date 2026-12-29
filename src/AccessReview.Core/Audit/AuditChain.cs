using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Audit;

/// <param name="Checked">How many events were read.</param>
/// <param name="HeadSeq">The last event that checked out, or null if none did.</param>
/// <param name="HeadHash">
/// That event's hash (genesis if none). The chain can't show its own tail being cut off, or a consistent
/// rewrite by the database owner; comparing this with a copy kept elsewhere can.
/// </param>
/// <param name="BrokenAt">The first event that fails, or null if every event checks out.</param>
public sealed record ChainReport(int Checked, long? HeadSeq, byte[] HeadHash, ChainBreak? BrokenAt)
{
    public bool Valid => BrokenAt is null;
}

public sealed record ChainBreak(long Seq, string Reason);

/// <summary>How the log compares with the hashes saved outside the database (#4).</summary>
/// <param name="Matching">How many saved hashes the log still has.</param>
public sealed record AnchorReport(int Matching, AuditAnchor? Latest, IReadOnlyList<AnchorProblem> Problems);

/// <param name="Seq">The event the file names, or null if the file couldn't be read.</param>
public sealed record AnchorProblem(string File, long? Seq, string Reason);

public static class AuditChain
{
    public const string ContentsChanged = "contents_changed";
    public const string LinkBroken = "link_broken";

    /// <summary>The log has a different hash for the event, or skips it: the history up to it was rewritten.</summary>
    public const string Rewritten = "rewritten";

    /// <summary>The log ends before the event.</summary>
    public const string CutShort = "cut_short";
    public const string Unreadable = "unreadable";

    /// <summary>Checks events in seq order and stops at the first one that fails.</summary>
    public static ChainReport Verify(IEnumerable<AuditEvent> eventsInSeqOrder)
    {
        ArgumentNullException.ThrowIfNull(eventsInSeqOrder);
        var verifier = new Verifier();
        foreach (var e in eventsInSeqOrder)
        {
            if (!verifier.Add(e))
            {
                break;
            }
        }
        return verifier.Report();
    }

    /// <summary>Streams the log from the database one event at a time, so memory doesn't grow with it.</summary>
    public static async Task<ChainReport> VerifyAsync(AppDbContext db, CancellationToken cancellationToken) =>
        (await VerifyAsync(db, [], cancellationToken)).Chain;

    /// <param name="saved">Read before the log is, or a hash saved meanwhile could name an event this misses.</param>
    public static async Task<(ChainReport Chain, AnchorReport Anchors)> VerifyAsync(
        AppDbContext db, IReadOnlyList<AnchorFile> saved, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(saved);
        var wanted = saved.Select(f => f.Anchor?.Seq).OfType<long>().ToHashSet();
        var found = new Dictionary<long, string>();
        var verifier = new Verifier();
        await foreach (var e in db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq).AsAsyncEnumerable()
            .WithCancellation(cancellationToken))
        {
            if (!verifier.Add(e))
            {
                break;
            }
            if (wanted.Contains(e.Seq))
            {
                found[e.Seq] = Convert.ToHexStringLower(e.Hash);
            }
        }
        var chain = verifier.Report();
        return (chain, Compare(saved, found, chain));
    }

    private static AnchorReport Compare(IReadOnlyList<AnchorFile> saved, Dictionary<long, string> found, ChainReport chain)
    {
        var problems = new List<AnchorProblem>();
        var matching = 0;
        foreach (var (file, anchor) in saved)
        {
            if (anchor is null)
            {
                problems.Add(new AnchorProblem(file, null, Unreadable));
            }
            else if (found.TryGetValue(anchor.Seq, out var hash) && hash == anchor.Hash)
            {
                matching++;
            }
            else if (anchor.Seq <= (chain.HeadSeq ?? 0))
            {
                problems.Add(new AnchorProblem(file, anchor.Seq, Rewritten));
            }
            // Past a break nothing was read, so nothing can be said; the break itself is the answer.
            else if (chain.Valid)
            {
                problems.Add(new AnchorProblem(file, anchor.Seq, CutShort));
            }
        }
        return new AnchorReport(matching, saved.LastOrDefault(f => f.Anchor is not null)?.Anchor, problems);
    }

    private sealed class Verifier
    {
        private byte[] _expectedPrev = AuditHash.Genesis();
        private int _count;
        private long? _headSeq;
        private ChainBreak? _broken;

        /// <summary>False once an event fails; later events aren't worth checking against a broken link.</summary>
        public bool Add(AuditEvent e)
        {
            _count++;
            // The link first: if an earlier event was removed, this one's contents may be fine
            // and "link broken" is the more useful answer.
            if (!e.PrevHash.AsSpan().SequenceEqual(_expectedPrev))
            {
                _broken = new ChainBreak(e.Seq, LinkBroken);
                return false;
            }
            if (!AuditHash.Compute(e).AsSpan().SequenceEqual(e.Hash))
            {
                _broken = new ChainBreak(e.Seq, ContentsChanged);
                return false;
            }
            _expectedPrev = e.Hash;
            _headSeq = e.Seq;
            return true;
        }

        public ChainReport Report() => new(_count, _headSeq, _expectedPrev, _broken);
    }
}
