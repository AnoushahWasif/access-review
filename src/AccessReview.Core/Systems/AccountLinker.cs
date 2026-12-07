using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Systems;

/// <summary>Links accounts to people by email (S6). Manual links are the Admin's decision and are never changed here.</summary>
public sealed class AccountLinker(AppDbContext db)
{
    public const string Email = "email";
    public const string Manual = "manual";

    /// <summary>
    /// Re-links the automatic accounts of one system, or of every system when
    /// <paramref name="systemId"/> is null. Returns how many links changed. The caller saves.
    /// </summary>
    public async Task<int> LinkByEmailAsync(Guid? systemId, CancellationToken cancellationToken)
    {
        // FOR UPDATE: an Admin's manual link committed meanwhile either waits for us, or makes the
        // row drop out of this query when Postgres re-checks it, so we never overwrite it.
        var accounts = systemId is { } id
            ? await db.Accounts.FromSql($"""
                SELECT * FROM accounts WHERE system_id = {id} AND (link_source IS NULL OR link_source = 'email') FOR UPDATE
                """).ToListAsync(cancellationToken)
            : await db.Accounts.FromSql($"""
                SELECT * FROM accounts WHERE link_source IS NULL OR link_source = 'email' FOR UPDATE
                """).ToListAsync(cancellationToken);
        if (accounts.Count == 0)
        {
            return 0;
        }

        // Up to 50,000 people: small enough to match in memory, which keeps the case rule in one place.
        var people = await db.People.AsNoTracking().Select(p => new { p.Id, p.Email }).ToListAsync(cancellationToken);
        var personByEmail = people
            .GroupBy(p => p.Email, StringComparer.OrdinalIgnoreCase)
            // Two people with one email: linking either would be a guess, so neither (S6).
            .ToDictionary(g => g.Key, g => g.Count() == 1 ? g.Single().Id : (Guid?)null, StringComparer.OrdinalIgnoreCase);

        var changed = 0;
        foreach (var account in accounts)
        {
            var person = account.Email is { } email && personByEmail.TryGetValue(email, out var match) ? match : null;
            if (person is null)
            {
                // The email changed, went, or now matches two people: an automatic link follows the data.
                if (account.LinkSource == Email)
                {
                    account.PersonId = null;
                    account.LinkSource = null;
                    changed++;
                }
            }
            else if (account.PersonId != person)
            {
                account.PersonId = person;
                account.LinkSource = Email;
                changed++;
            }
        }
        return changed;
    }
}
