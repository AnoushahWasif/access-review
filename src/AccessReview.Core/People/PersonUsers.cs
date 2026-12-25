using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.People;

/// <summary>
/// Links people to app logins with the same email, so the reviewer rule knows which login is a
/// manager's and which grants are a reviewer's own (C1, SR6). A login with another address is linked by an
/// Admin instead (#91).
/// </summary>
public sealed class PersonUsers(AppDbContext db)
{
    /// <summary>
    /// The lock a people import and a snapshot hold, so a link made by hand and one made by email can't
    /// overwrite each other. Held until the caller's transaction ends.
    /// </summary>
    public Task LockAsync(CancellationToken cancellationToken) =>
        db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215317)", cancellationToken);

    /// <summary>Fills in missing links and returns how many it made. Never changes an existing link. The caller saves.</summary>
    public async Task<int> LinkByEmailAsync(CancellationToken cancellationToken)
    {
        var unlinked = await db.People.Where(p => p.UserId == null).ToListAsync(cancellationToken);
        if (unlinked.Count == 0)
        {
            return 0;
        }
        var taken = (await db.People.Where(p => p.UserId != null).Select(p => p.UserId!.Value).ToListAsync(cancellationToken))
            .ToHashSet();
        var users = await db.Users.AsNoTracking().Where(u => !u.NoPerson).Select(u => new { u.Id, u.Email }).ToListAsync(cancellationToken);
        var userByEmail = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
        foreach (var user in users.Where(u => u.Email is not null && !taken.Contains(u.Id)))
        {
            userByEmail.TryAdd(user.Email!, user.Id);
        }

        var linked = 0;
        // Two people with one email: either link would be a guess (same rule as accounts, S6).
        foreach (var group in unlinked.GroupBy(p => p.Email, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() == 1))
        {
            if (userByEmail.TryGetValue(group.Key, out var userId))
            {
                group.Single().UserId = userId;
                linked++;
            }
        }
        return linked;
    }
}
