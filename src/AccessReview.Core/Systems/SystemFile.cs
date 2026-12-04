using System.Globalization;
using System.Text.RegularExpressions;
using AccessReview.Core.Csv;

namespace AccessReview.Core.Systems;

public sealed record GrantRow(
    int Row, string AccountId, string Login, string? Email, string Entitlement, bool Privileged, DateTimeOffset? LastLogin);

public sealed record ParsedGrants(
    IReadOnlyList<GrantRow> Grants, IReadOnlyList<CsvProblem> Problems, IReadOnlyList<CsvProblem> Warnings, bool MoreProblems)
{
    public bool Ok => Problems.Count == 0;
}

/// <summary>The rules for a CSV system's export (S5): one row per grant.</summary>
public static partial class SystemFile
{
    public const string AccountId = "account_id";
    public const string Login = "login";
    public const string Email = "email";
    public const string Entitlement = "entitlement";
    public const string Privileged = "privileged";
    public const string LastLogin = "last_login";
    public const int MaxLength = 256;

    public static readonly IReadOnlyList<string> Columns = [AccountId, Login, Email, Entitlement, Privileged, LastLogin];

    private static readonly string[] Yes = ["true", "yes", "1"];
    private static readonly string[] No = ["", "false", "no", "0"];

    public static ParsedGrants Parse(CsvResult csv)
    {
        ArgumentNullException.ThrowIfNull(csv);
        if (!csv.Ok)
        {
            return new ParsedGrants([], csv.Problems, [], csv.MoreProblems);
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
        var grants = new List<GrantRow>();
        var grantRow = new Dictionary<(string, string), int>();
        var accounts = new Dictionary<string, GrantRow>(StringComparer.Ordinal);
        var entitlements = new Dictionary<string, GrantRow>(StringComparer.Ordinal);
        foreach (var row in csv.Rows)
        {
            var accountId = Required(row, AccountId, Problem);
            var login = Required(row, Login, Problem);
            var entitlement = Required(row, Entitlement, Problem);

            var email = row[Email].Trim() is { Length: > 0 } e ? e : null;
            if (email is not null && (email.Length > 320 || !email.Contains('@', StringComparison.Ordinal)))
            {
                Problem(row.Row, Email, "Not an email address.");
            }

            var flag = row[Privileged].Trim();
            var privileged = Yes.Contains(flag, StringComparer.OrdinalIgnoreCase);
            if (!privileged && !No.Contains(flag, StringComparer.OrdinalIgnoreCase))
            {
                Problem(row.Row, Privileged, "Must be true or false (or yes/no, 1/0), or empty for false.");
            }

            DateTimeOffset? lastLogin = null;
            if (row[LastLogin].Trim() is { Length: > 0 } text)
            {
                // ISO dates only: 03/04/2026 means different days in different countries.
                if (IsoDate().IsMatch(text)
                    && DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    lastLogin = parsed.ToUniversalTime();
                }
                else
                {
                    Problem(row.Row, LastLogin, "Must be an ISO date or time, like 2026-11-30 or 2026-11-30T09:15:00Z.");
                }
            }

            if (accountId is null || login is null || entitlement is null)
            {
                continue;
            }
            var grant = new GrantRow(row.Row, accountId, login, email, entitlement, privileged, lastLogin);

            if (!grantRow.TryAdd((accountId, entitlement), row.Row))
            {
                warnings.Add(new CsvProblem(row.Row, null, $"Same grant as row {grantRow[(accountId, entitlement)]}; counted once."));
                continue;
            }
            if (accounts.TryGetValue(accountId, out var first))
            {
                if (first.Login != login || !string.Equals(first.Email, email, StringComparison.OrdinalIgnoreCase))
                {
                    Problem(row.Row, Login, $"Account '{accountId}' has a different login or email on row {first.Row}.");
                }
            }
            else
            {
                accounts[accountId] = grant;
            }
            if (entitlements.TryGetValue(entitlement, out var firstUse))
            {
                if (firstUse.Privileged != privileged)
                {
                    Problem(row.Row, Privileged, $"'{entitlement}' is marked differently on row {firstUse.Row}.");
                }
            }
            else
            {
                entitlements[entitlement] = grant;
            }
            grants.Add(grant);
        }

        return problems.Count == 0
            ? new ParsedGrants(grants, [], warnings, false)
            : new ParsedGrants([], problems, warnings, more);
    }

    private static string? Required(CsvRow row, string column, Action<int, string, string> problem)
    {
        var value = row[column].Trim();
        if (value.Length is 0 or > MaxLength)
        {
            problem(row.Row, column, $"Required, at most {MaxLength} characters.");
            return null;
        }
        return value;
    }

    [GeneratedRegex(@"^[0-9]{4}-[0-9]{2}-[0-9]{2}")]
    private static partial Regex IsoDate();
}
