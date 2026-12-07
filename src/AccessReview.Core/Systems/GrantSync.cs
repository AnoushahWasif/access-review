using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Systems;

/// <summary>One grant as a source reports it, whether a CSV row or a GitHub membership.</summary>
public sealed record SyncedGrant(
    string AccountId, string Login, string? Email, string Entitlement, string EntitlementName, bool Privileged,
    DateTimeOffset? LastLogin);

/// <summary>A system's accounts, entitlements and grants as they are before a sync.</summary>
public sealed class SystemState
{
    internal SystemState(
        Dictionary<string, Account> accounts, Dictionary<string, Entitlement> entitlements,
        Dictionary<(Guid, Guid), Grant> grants)
    {
        Accounts = accounts;
        Entitlements = entitlements;
        Grants = grants;
    }

    internal Dictionary<string, Account> Accounts { get; }

    internal Dictionary<string, Entitlement> Entitlements { get; }

    internal Dictionary<(Guid AccountId, Guid EntitlementId), Grant> Grants { get; }

    public int ActiveGrants => Grants.Values.Count(g => g.RemovedAt is null);
}

/// <summary>
/// How any sync changes grants (decision 11), shared by CSV uploads and GitHub fetches so the two
/// can't drift: accounts match on the system's stable id, missing grants are marked removed
/// rather than deleted, and a grant that comes back is the same row.
/// </summary>
public sealed class GrantSync(AppDbContext db)
{
    public const string AccountsAdded = "accountsAdded";
    public const string AccountsUpdated = "accountsUpdated";
    public const string GrantsAdded = "grantsAdded";
    public const string GrantsKept = "grantsKept";
    public const string GrantsReturned = "grantsReturned";
    public const string GrantsRemoved = "grantsRemoved";

    public async Task<SystemState> LoadAsync(Guid systemId, CancellationToken cancellationToken)
    {
        var accounts = await db.Accounts.Where(a => a.SystemId == systemId)
            .ToDictionaryAsync(a => a.ExternalId, StringComparer.Ordinal, cancellationToken);
        var entitlements = await db.Entitlements.Where(e => e.SystemId == systemId)
            .ToDictionaryAsync(e => e.Key, StringComparer.Ordinal, cancellationToken);
        var accountIds = accounts.Values.Select(a => a.Id).ToList();
        var grants = await db.Grants.Where(g => accountIds.Contains(g.AccountId))
            .ToDictionaryAsync(g => (g.AccountId, g.EntitlementId), cancellationToken);
        return new SystemState(accounts, entitlements, grants);
    }

    /// <summary>How many active grants <paramref name="incoming"/> would mark removed.</summary>
    public static int Removals(SystemState state, IEnumerable<SyncedGrant> incoming)
    {
        ArgumentNullException.ThrowIfNull(state);
        var present = incoming.Select(g => (g.AccountId, g.Entitlement)).ToHashSet();
        var externalIdOf = state.Accounts.Values.ToDictionary(a => a.Id, a => a.ExternalId);
        var keyOf = state.Entitlements.Values.ToDictionary(e => e.Id, e => e.Key);
        return state.Grants.Values.Count(g => g.RemovedAt is null && !present.Contains((externalIdOf[g.AccountId], keyOf[g.EntitlementId])));
    }

    /// <summary>
    /// Brings the tracked state in line with <paramref name="incoming"/>, stamped with <paramref name="run"/>.
    /// Only call this with a complete set from a successful fetch: anything missing is removed (SR13).
    /// The caller saves.
    /// </summary>
    public Dictionary<string, int> Apply(
        SystemState state, Guid systemId, IReadOnlyList<SyncedGrant> incoming, SyncRun run, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(run);
        var counts = new Dictionary<string, int>
        {
            [AccountsAdded] = 0,
            [AccountsUpdated] = 0,
            [GrantsAdded] = 0,
            [GrantsKept] = 0,
            [GrantsReturned] = 0,
            [GrantsRemoved] = 0,
        };
        var activeBefore = state.Grants.Values.Where(g => g.RemovedAt is null).ToList();

        foreach (var rows in incoming.GroupBy(g => g.AccountId))
        {
            var first = rows.First();
            var lastLogin = rows.Max(r => r.LastLogin);
            if (!state.Accounts.TryGetValue(first.AccountId, out var account))
            {
                account = new Account { SystemId = systemId, ExternalId = first.AccountId, Login = first.Login };
                db.Accounts.Add(account);
                state.Accounts[first.AccountId] = account;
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
                if (!state.Entitlements.TryGetValue(row.Entitlement, out var entitlement))
                {
                    entitlement = new Entitlement { SystemId = systemId, Key = row.Entitlement, DisplayName = row.EntitlementName };
                    db.Entitlements.Add(entitlement);
                    state.Entitlements[row.Entitlement] = entitlement;
                }
                entitlement.DisplayName = row.EntitlementName;
                entitlement.Privileged = row.Privileged;

                if (state.Grants.TryGetValue((account.Id, entitlement.Id), out var grant))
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
                    grant = new Grant
                    {
                        AccountId = account.Id,
                        EntitlementId = entitlement.Id,
                        FirstSeenSyncId = run.Id,
                        LastSeenSyncId = run.Id,
                    };
                    db.Grants.Add(grant);
                    state.Grants[(account.Id, entitlement.Id)] = grant;
                    counts[GrantsAdded]++;
                }
            }
        }
        foreach (var gone in activeBefore.Where(g => g.LastSeenSyncId != run.Id))
        {
            gone.RemovedAt = now;
            gone.RemovedBySyncId = run.Id;
            counts[GrantsRemoved]++;
        }
        return counts;
    }
}
