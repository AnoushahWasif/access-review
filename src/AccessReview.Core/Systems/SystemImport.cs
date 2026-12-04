using System.Globalization;
using System.Text.Json;
using AccessReview.Core.Audit;
using AccessReview.Core.Csv;
using AccessReview.Core.Database;
using AccessReview.Core.Uploads;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Systems;

/// <summary>A CSV upload is a sync run of its system (decision 11, S5), with the same removal rules as a GitHub fetch.</summary>
public sealed class SystemImport(AppDbContext db, AuditLog audit, TimeProvider time)
{
    public const string AccountsAdded = "accountsAdded";
    public const string AccountsUpdated = "accountsUpdated";
    public const string GrantsAdded = "grantsAdded";
    public const string GrantsKept = "grantsKept";
    public const string GrantsReturned = "grantsReturned";
    public const string GrantsRemoved = "grantsRemoved";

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

        var accounts = await db.Accounts.Where(a => a.SystemId == systemId)
            .ToDictionaryAsync(a => a.ExternalId, StringComparer.Ordinal, cancellationToken);
        var entitlements = await db.Entitlements.Where(e => e.SystemId == systemId)
            .ToDictionaryAsync(e => e.Key, StringComparer.Ordinal, cancellationToken);
        var accountIds = accounts.Values.Select(a => a.Id).ToList();
        var grants = await db.Grants.Where(g => accountIds.Contains(g.AccountId))
            .ToDictionaryAsync(g => (g.AccountId, g.EntitlementId), cancellationToken);

        var inFile = file.Grants.Select(g => (g.AccountId, g.Entitlement)).ToHashSet();
        var externalIdOf = accounts.Values.ToDictionary(a => a.Id, a => a.ExternalId);
        var keyOf = entitlements.Values.ToDictionary(e => e.Id, e => e.Key);
        var active = grants.Values.Where(g => g.RemovedAt is null).ToList();
        var removing = active.Count(g => !inFile.Contains((externalIdOf[g.AccountId], keyOf[g.EntitlementId])));
        // More than 20% gone at once is more likely a cut-off export than a clean-up.
        if (removing * 5 > active.Count && !confirm)
        {
            return new ImportOutcome(
                ImportStatus.NeedsConfirm, [], file.Warnings,
                new Dictionary<string, int> { [GrantsRemoved] = removing, ["activeGrants"] = active.Count },
                Message: string.Create(CultureInfo.InvariantCulture,
                    $"This file would remove {removing} of {active.Count} grants. If that's right, upload it again with confirm."));
        }

        var now = time.GetUtcNow();
        var run = new SyncRun { SystemId = systemId, Source = SyncRun.CsvUpload, UploadedFileSha256 = fileSha256, StartedAt = now };
        db.SyncRuns.Add(run);

        var counts = new Dictionary<string, int>
        {
            [AccountsAdded] = 0,
            [AccountsUpdated] = 0,
            [GrantsAdded] = 0,
            [GrantsKept] = 0,
            [GrantsReturned] = 0,
            [GrantsRemoved] = 0,
        };
        foreach (var rows in file.Grants.GroupBy(g => g.AccountId))
        {
            var first = rows.First();
            var lastLogin = rows.Max(r => r.LastLogin);
            if (!accounts.TryGetValue(first.AccountId, out var account))
            {
                account = new Account { SystemId = systemId, ExternalId = first.AccountId, Login = first.Login };
                db.Accounts.Add(account);
                accounts[first.AccountId] = account;
                counts[AccountsAdded]++;
            }
            else if (account.Login != first.Login || account.Email != first.Email || account.LastLoginAt != lastLogin)
            {
                counts[AccountsUpdated]++;
            }
            // A rename on the system side: same account id, new login (S4, S5).
            account.Login = first.Login;
            account.Email = first.Email;
            account.LastLoginAt = lastLogin;

            foreach (var row in rows)
            {
                if (!entitlements.TryGetValue(row.Entitlement, out var entitlement))
                {
                    entitlement = new Entitlement { SystemId = systemId, Key = row.Entitlement, DisplayName = row.Entitlement };
                    db.Entitlements.Add(entitlement);
                    entitlements[row.Entitlement] = entitlement;
                }
                entitlement.Privileged = row.Privileged;

                if (grants.TryGetValue((account.Id, entitlement.Id), out var grant))
                {
                    grant.LastSeenSyncId = run.Id;
                    if (grant.RemovedAt is null)
                    {
                        counts[GrantsKept]++;
                    }
                    else
                    {
                        // The same grant back again: history stays on one row (decision 11).
                        grant.RemovedAt = null;
                        grant.RemovedBySyncId = null;
                        counts[GrantsReturned]++;
                    }
                }
                else
                {
                    db.Grants.Add(new Grant
                    {
                        AccountId = account.Id,
                        EntitlementId = entitlement.Id,
                        FirstSeenSyncId = run.Id,
                        LastSeenSyncId = run.Id,
                    });
                    counts[GrantsAdded]++;
                }
            }
        }
        foreach (var gone in active.Where(g => g.LastSeenSyncId != run.Id))
        {
            gone.RemovedAt = now;
            gone.RemovedBySyncId = run.Id;
            counts[GrantsRemoved]++;
        }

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
