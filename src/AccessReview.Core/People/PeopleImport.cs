using System.Globalization;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Systems;
using AccessReview.Core.Uploads;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.People;

/// <summary>Writes a parsed HR export (S3): all of it in one transaction, or none of it.</summary>
public sealed class PeopleImport(AppDbContext db, AuditLog audit, TimeProvider time)
{
    public const string Added = "added";
    public const string Updated = "updated";
    public const string Unchanged = "unchanged";
    public const string MarkedLeft = "markedLeft";
    public const string Returned = "returned";
    public const string AccountsLinked = "accountsLinked";

    public async Task<ImportOutcome> ApplyAsync(
        ParsedPeople file, bool confirm, Guid? actorUserId, Guid? uploadId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (!file.Ok)
        {
            return ImportOutcome.Rejected(file.Problems, file.MoreProblems) with { Warnings = file.Warnings };
        }

        // Joins the caller's transaction if there is one, so the import job can store the
        // outcome in the same commit as the import; otherwise uses its own.
        await using var own = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(cancellationToken)
            : null;
        // Two imports at once would each mark the other's new people as left.
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215317)", cancellationToken);

        var existing = await db.People.ToDictionaryAsync(p => p.EmployeeId, StringComparer.Ordinal, cancellationToken);
        var inFile = file.People.ToDictionary(p => p.EmployeeId, StringComparer.Ordinal);
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);

        var active = existing.Values.Count(p => p.Status == PersonStatus.Active);
        var leaving = existing.Values.Count(p => p.Status == PersonStatus.Active
            && (!inFile.TryGetValue(p.EmployeeId, out var row) || row.Status == PersonStatus.Left));
        // More than 20% leaving at once is more likely a cut-off export than a layoff.
        if (leaving * 5 > active && !confirm)
        {
            return new ImportOutcome(
                ImportStatus.NeedsConfirm, [], file.Warnings,
                new Dictionary<string, int> { [MarkedLeft] = leaving, ["active"] = active },
                Message: string.Create(CultureInfo.InvariantCulture,
                    $"This file would mark {leaving} of {active} active people as left. If that's right, upload it again with confirm."));
        }

        var changed = new HashSet<string>(StringComparer.Ordinal);
        var addedIds = new HashSet<string>(StringComparer.Ordinal);
        int left = 0, returned = 0;
        foreach (var row in file.People)
        {
            if (!existing.TryGetValue(row.EmployeeId, out var person))
            {
                person = new Person { EmployeeId = row.EmployeeId, Email = row.Email, DisplayName = row.Name };
                db.People.Add(person);
                existing[row.EmployeeId] = person;
                addedIds.Add(row.EmployeeId);
            }
            else if (person.Status != row.Status)
            {
                if (row.Status == PersonStatus.Left)
                {
                    left++;
                }
                else
                {
                    returned++;
                }
            }
            if (Set(person, row))
            {
                changed.Add(row.EmployeeId);
            }
        }
        foreach (var gone in existing.Values.Where(p => p.Status == PersonStatus.Active && !inFile.ContainsKey(p.EmployeeId)))
        {
            gone.Status = PersonStatus.Left;
            gone.EndedOn = today;
            changed.Add(gone.EmployeeId);
            left++;
        }
        await db.SaveChangesAsync(cancellationToken);

        // Managers second: every person now has a row, so a manager listed below their
        // report in the file is already there to point at.
        foreach (var row in file.People)
        {
            var person = existing[row.EmployeeId];
            var managerId = row.ManagerEmployeeId is { } m ? existing[m].Id : (Guid?)null;
            if (person.ManagerId != managerId)
            {
                person.ManagerId = managerId;
                changed.Add(row.EmployeeId);
            }
        }
        await db.SaveChangesAsync(cancellationToken);

        // Emails may have changed: automatic account links follow them in every system (S6).
        var linked = await new AccountLinker(db).LinkByEmailAsync(null, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);

        var added = addedIds.Count;
        var updated = changed.Count(id => inFile.ContainsKey(id) && !addedIds.Contains(id));
        var counts = new Dictionary<string, int>
        {
            [Added] = added,
            [Updated] = updated,
            [Unchanged] = file.People.Count - added - updated,
            [MarkedLeft] = left,
            [Returned] = returned,
            [AccountsLinked] = linked,
        };
        // Counts only: the log can never be erased, so no names or emails go in it (#52).
        await audit.WriteAsync(actorUserId, "people.imported", "upload", uploadId, counts, cancellationToken);
        if (own is not null)
        {
            await own.CommitAsync(cancellationToken);
        }
        return new ImportOutcome(ImportStatus.Applied, [], file.Warnings, counts);
    }

    /// <summary>Copies the row's values onto the person; true if anything changed.</summary>
    private static bool Set(Person person, PersonRow row)
    {
        var changed = person.Email != row.Email || person.DisplayName != row.Name || person.Department != row.Department
            || person.Status != row.Status || person.EndedOn != row.EndDate;
        person.Email = row.Email;
        person.DisplayName = row.Name;
        person.Department = row.Department;
        person.Status = row.Status;
        person.EndedOn = row.EndDate;
        return changed;
    }
}
