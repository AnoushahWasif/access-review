using System.Globalization;
using System.Text.Json;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.Database;
using AccessReview.Core.Remediations;
using AccessReview.Core.Uploads;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Systems;

/// <summary>A CSV upload is a sync run of its system (decision 11, S5), with the same removal rules as a GitHub fetch.</summary>
public sealed class SystemImport(AppDbContext db, AuditLog audit, TimeProvider time)
{
    public const string AccountsAdded = GrantSync.AccountsAdded;
    public const string AccountsUpdated = GrantSync.AccountsUpdated;
    public const string GrantsAdded = GrantSync.GrantsAdded;
    public const string GrantsKept = GrantSync.GrantsKept;
    public const string GrantsReturned = GrantSync.GrantsReturned;
    public const string GrantsRemoved = GrantSync.GrantsRemoved;
    public const string AccountsLinked = "accountsLinked";

    private readonly GrantSync _sync = new(db);

    public async Task<ImportOutcome> ApplyAsync(
        Guid systemId, ParsedGrants file, string fileSha256, bool confirm, Guid? actorUserId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.Ok)
        {
            return ImportOutcome.Rejected(file.Problems, file.MoreProblems) with { Warnings = file.Warnings };
        }

        await using var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        // One sync of a system at a time; a second waits here and then sees the first's result.
        var system = (await db.Systems.FromSql($"SELECT * FROM systems WHERE id = {systemId} FOR UPDATE")
            .ToListAsync(cancellationToken)).SingleOrDefault();
        if (system is not { Kind: ConnectedSystem.Csv })
        {
            return ImportOutcome.Rejected([new CsvProblem(0, null, "This system doesn't exist or doesn't take CSV uploads.")]);
        }

        var incoming = file.Grants
            .Select(g => new SyncedGrant(g.AccountId, g.Login, g.Email, g.Entitlement, g.Entitlement, g.Privileged, g.LastLogin))
            .ToList();
        var state = await _sync.LoadAsync(systemId, cancellationToken);
        var active = state.ActiveGrants;
        var removing = GrantSync.Removals(state, incoming);
        // More than 20% gone at once is more likely a cut-off export than a clean-up.
        if (removing * 5 > active && !confirm)
        {
            return new ImportOutcome(
                ImportStatus.NeedsConfirm, [], file.Warnings,
                new Dictionary<string, int> { [GrantsRemoved] = removing, ["activeGrants"] = active },
                Message: string.Create(CultureInfo.InvariantCulture,
                    $"This file would remove {removing} of {active} grants. If that's right, upload it again with confirm."));
        }

        var now = time.GetUtcNow();
        var run = new SyncRun { SystemId = systemId, Source = SyncRun.CsvUpload, UploadedFileSha256 = fileSha256, StartedAt = now };
        db.SyncRuns.Add(run);
        var counts = _sync.Apply(state, systemId, incoming, run, now);

        await db.SaveChangesAsync(cancellationToken);
        counts[AccountsLinked] = await new AccountLinker(db).LinkByEmailAsync(systemId, cancellationToken);
        (counts[RemediationCheck.VerifiedCount], counts[RemediationCheck.ReopenedCount]) =
            await new RemediationCheck(db, audit).RunAsync(systemId, run, actorUserId, now, cancellationToken);

        run.Status = SyncRun.Succeeded;
        run.FinishedAt = now;
        run.Counts = JsonSerializer.Serialize(counts);
        await db.SaveChangesAsync(cancellationToken);
        // Counts only, as for people (#52).
        await audit.WriteAsync(actorUserId, "system.synced", "system", systemId, counts, cancellationToken);
        if (own is not null)
        {
            await own.CommitAsync(cancellationToken);
        }
        return new ImportOutcome(ImportStatus.Applied, [], file.Warnings, counts);
    }
}
