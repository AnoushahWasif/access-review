using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Audit;

/// <param name="Written">The day's anchor, if this run wrote one.</param>
/// <param name="Mismatch">The last anchor, if the log no longer has the event it names.</param>
public sealed record AnchorRun(AuditAnchor? Written, AuditAnchor? Mismatch);

/// <summary>Saves the log's latest hash once a day (UTC), and checks the previous one still holds.</summary>
public sealed class AuditAnchorWriter(AppDbContext db, AuditAnchors anchors, TimeProvider time)
{
    public async Task<AnchorRun> RunAsync(CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var day = DateOnly.FromDateTime(now.UtcDateTime);
        if (anchors.Has(day))
        {
            return new AnchorRun(null, null);
        }

        // One worker at a time from here. Moving a file without overwriting isn't a single step on Linux: .NET looks
        // for the target first, so two workers could both find nothing and the second replace the first one's.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215319)", cancellationToken);
        if (anchors.Has(day))
        {
            return new AnchorRun(null, null);
        }
        var head = await db.AuditEvents.AsNoTracking().OrderByDescending(e => e.Seq)
            .Select(e => new { e.Seq, e.Hash }).FirstOrDefaultAsync(cancellationToken);

        // Only the last one: this is an early warning in the worker's log. The full check compares them all.
        AuditAnchor? mismatch = null;
        if (anchors.Read().LastOrDefault(a => a.Anchor is not null)?.Anchor is { } last)
        {
            var hash = await db.AuditEvents.AsNoTracking().Where(e => e.Seq == last.Seq).Select(e => e.Hash)
                .SingleOrDefaultAsync(cancellationToken);
            mismatch = hash is null || Convert.ToHexStringLower(hash) != last.Hash ? last : null;
        }
        if (head is null)
        {
            return new AnchorRun(null, mismatch);
        }

        // Even after a mismatch: the old anchor stays as the proof, and this one pins what the log says now.
        var anchor = new AuditAnchor(head.Seq, Convert.ToHexStringLower(head.Hash), now);
        return new AnchorRun(anchors.Write(day, anchor) ? anchor : null, mismatch);
    }
}
