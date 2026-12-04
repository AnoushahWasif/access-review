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

public static class AuditChain
{
    public const string ContentsChanged = "contents_changed";
    public const string LinkBroken = "link_broken";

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
    public static async Task<ChainReport> VerifyAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(db);
        var verifier = new Verifier();
        await foreach (var e in db.AuditEvents.AsNoTracking().OrderBy(e => e.Seq).AsAsyncEnumerable()
            .WithCancellation(cancellationToken))
        {
            if (!verifier.Add(e))
            {
                break;
            }
        }
        return verifier.Report();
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
