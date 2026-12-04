using System.Globalization;
using AccessReview.Core.Csv;

namespace AccessReview.Core.People;

public sealed record PersonRow(
    int Row, string EmployeeId, string Email, string Name, string? Department, string? ManagerEmployeeId,
    string Status, DateOnly? EndDate);

public sealed record ParsedPeople(
    IReadOnlyList<PersonRow> People, IReadOnlyList<CsvProblem> Problems, IReadOnlyList<CsvProblem> Warnings,
    bool MoreProblems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>The rules for <c>people.csv</c> (S3), checked before anything touches the database.</summary>
public static class PeopleFile
{
    public const string EmployeeId = "employee_id";
    public const string Email = "email";
    public const string Name = "name";
    public const string Department = "department";
    public const string Manager = "manager_employee_id";
    public const string Status = "status";
    public const string EndDate = "end_date";
    public const int MaxLength = 256;
    public const int MaxEmailLength = 320;

    public static readonly IReadOnlyList<string> Columns = [EmployeeId, Email, Name, Department, Manager, Status, EndDate];

    public static ParsedPeople Parse(CsvResult csv)
    {
        ArgumentNullException.ThrowIfNull(csv);
        if (!csv.Ok)
        {
            return new ParsedPeople([], csv.Problems, [], csv.MoreProblems);
        }

        var problems = new List<CsvProblem>();
        var more = false;
        void Problem(int row, string column, string reason)
        {
            if (problems.Count < CsvReader.MaxProblems)
            {
                problems.Add(new CsvProblem(row, column, reason));
            }
            else
            {
                more = true;
            }
        }

        var warnings = new List<CsvProblem>();
        var people = new List<PersonRow>();
        var rowOf = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in csv.Rows)
        {
            var id = row[EmployeeId].Trim();
            if (id.Length is 0 or > MaxLength)
            {
                Problem(row.Row, EmployeeId, $"Required, at most {MaxLength} characters.");
            }
            else if (!rowOf.TryAdd(id, row.Row))
            {
                Problem(row.Row, EmployeeId, $"Also on row {rowOf[id]}. Each person appears once.");
            }

            var email = row[Email].Trim();
            if (email.Length is 0 or > MaxEmailLength || !email.Contains('@', StringComparison.Ordinal)
                || email.Any(char.IsWhiteSpace))
            {
                Problem(row.Row, Email, "Needs an email address.");
            }

            var name = row[Name].Trim();
            if (name.Length == 0)
            {
                Problem(row.Row, Name, "Required.");
            }
            else if (name.Length > MaxLength)
            {
                name = name[..MaxLength];
                warnings.Add(new CsvProblem(row.Row, Name, $"Cut to {MaxLength} characters."));
            }

            var department = Optional(row[Department]);
            if (department?.Length > MaxLength)
            {
                Problem(row.Row, Department, $"At most {MaxLength} characters.");
            }

            var manager = Optional(row[Manager]);
            if (manager is not null && manager == id)
            {
                Problem(row.Row, Manager, "A person can't be their own manager.");
            }

            var statusText = row[Status].Trim();
            var status = statusText.Equals(PersonStatus.Active, StringComparison.OrdinalIgnoreCase) ? PersonStatus.Active
                : statusText.Equals(PersonStatus.Left, StringComparison.OrdinalIgnoreCase) ? PersonStatus.Left
                : "";
            if (status.Length == 0)
            {
                Problem(row.Row, Status, "Must be active or left.");
            }

            DateOnly? endDate = null;
            if (Optional(row[EndDate]) is { } text)
            {
                if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
                {
                    endDate = parsed;
                }
                else
                {
                    Problem(row.Row, EndDate, "Must be a date like 2026-12-31.");
                }
            }
            else if (status == PersonStatus.Left)
            {
                Problem(row.Row, EndDate, "Required when status is left.");
            }

            people.Add(new PersonRow(row.Row, id, email, name, department, manager, status, endDate));
        }

        foreach (var person in people.Where(p => p.ManagerEmployeeId is { } m && m != p.EmployeeId && !rowOf.ContainsKey(m)))
        {
            Problem(person.Row, Manager, $"No one in this file has employee id '{person.ManagerEmployeeId}'.");
        }
        foreach (var loop in ManagerLoops(people, rowOf))
        {
            Problem(loop.Row, Manager, $"Managers go round in a loop: {loop.Chain}.");
        }

        return problems.Count == 0
            ? new ParsedPeople(people, [], warnings, false)
            : new ParsedPeople([], problems, warnings, more);
    }

    private static string? Optional(string value) => value.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    /// <summary>Each loop once, reported on the row of its earliest member.</summary>
    private static List<(int Row, string Chain)> ManagerLoops(List<PersonRow> people, Dictionary<string, int> rowOf)
    {
        var managerOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in people)
        {
            if (p.ManagerEmployeeId is { } m && m != p.EmployeeId && rowOf.ContainsKey(m))
            {
                managerOf.TryAdd(p.EmployeeId, m);
            }
        }

        var loops = new List<(int, string)>();
        var done = new HashSet<string>(StringComparer.Ordinal);
        foreach (var start in managerOf.Keys)
        {
            // Walk up from here; a name seen twice on this walk closes a loop.
            var path = new List<string>();
            var onPath = new HashSet<string>(StringComparer.Ordinal);
            string? current = start;
            while (current is not null && !done.Contains(current) && onPath.Add(current))
            {
                path.Add(current);
                current = managerOf.GetValueOrDefault(current);
            }
            if (current is not null && onPath.Contains(current))
            {
                var cycle = path.SkipWhile(id => id != current).ToList();
                loops.Add((cycle.Min(id => rowOf[id]), string.Join(" → ", cycle.Append(current))));
            }
            done.UnionWith(path);
        }
        return loops;
    }
}
