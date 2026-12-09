using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Systems;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Remediations;

/// <summary>
/// Checks every unverified remediation of a system against a sync (R2). Only a successful,
/// complete sync may call this, inside the transaction that applies it (SR13), so a sync that
/// fails or rolls back verifies nothing.
/// </summary>
public sealed class RemediationCheck(AppDbContext db, AuditLog audit)
{
    public const string VerifiedCount = "remediationsVerified";
    public const string ReopenedCount = "remediationsReopened";

    /// <summary>Call after the run's grant changes are saved and before any audit event of the sync.</summary>
    public async Task<(int Verified, int Reopened)> RunAsync(
        Guid systemId, SyncRun run, Guid? actorUserId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        // Locked so an owner marking one done waits and then sees the result. Audit writes take
        // their lock after this one, here and in the mark-done endpoint, so the two can't deadlock.
        var pending = await db.Remediations.FromSql($"""
            SELECT r.* FROM remediations r
            JOIN grants g ON g.id = r.grant_id
            JOIN accounts a ON a.id = g.account_id
            WHERE a.system_id = {systemId} AND r.status <> 'verified'
            ORDER BY r.id
            FOR UPDATE OF r
            """).ToListAsync(cancellationToken);
        if (pending.Count == 0)
        {
            return (0, 0);
        }

        var grantIds = pending.Select(r => r.GrantId).ToList();
        var removed = (await db.Grants.Where(g => grantIds.Contains(g.Id) && g.RemovedAt != null)
            .Select(g => g.Id).ToListAsync(cancellationToken)).ToHashSet();
        int verified = 0, reopened = 0;
        foreach (var remediation in pending)
        {
            if (removed.Contains(remediation.GrantId))
            {
                // Gone is gone, whether or not anyone marked it done first.
                var wasMarkedDone = remediation.Status == Remediation.MarkedDone;
                remediation.Status = Remediation.Verified;
                remediation.VerifiedAt = now;
                remediation.VerifiedBySyncId = run.Id;
                await audit.WriteAsync(actorUserId, "remediation.verified", "remediation", remediation.Id,
                    new { syncRunId = run.Id, wasMarkedDone }, cancellationToken);
                verified++;
            }
            else if (remediation.Status == Remediation.MarkedDone)
            {
                remediation.Status = Remediation.Open;
                remediation.MarkedDoneAt = null;
                remediation.TimesReopened++;
                await audit.WriteAsync(actorUserId, "remediation.reopened", "remediation", remediation.Id,
                    new { syncRunId = run.Id, timesReopened = remediation.TimesReopened }, cancellationToken);
                reopened++;
            }
        }
        return (verified, reopened);
    }
}
