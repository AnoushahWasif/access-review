using System.Security.Claims;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Systems;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Systems;

internal static class AccountEndpoints
{
    private const int MaxPageSize = 200;

    public static RouteGroupBuilder MapAccountEndpoints(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/api/v1/accounts").RequireAuthorization(Policies.Admin);
        accounts.MapGet("", ListAsync);
        accounts.MapPut("/{id:guid}/person", LinkAsync);
        return accounts;
    }

    /// <summary>
    /// <c>unlinked</c>: every account with no person. <c>undecided</c>: only those nobody has looked at, each
    /// with the person its login fits, if there's exactly one (#82).
    /// </summary>
    private static async Task<IResult> ListAsync(
        AppDbContext db, bool? unlinked = null, bool? undecided = null, Guid? systemId = null, int? page = null, int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        var size = pageSize ?? 50;
        var number = page ?? 1;
        if (size is < 1 or > MaxPageSize || number < 1)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["page"] = [$"page from 1, pageSize 1 to {MaxPageSize}."],
            });
        }
        var query = db.Accounts.AsNoTracking();
        if (unlinked == true)
        {
            query = query.Where(a => a.PersonId == null);
        }
        if (undecided == true)
        {
            query = query.Where(a => a.PersonId == null && a.LinkSource == null);
        }
        if (systemId is not null)
        {
            query = query.Where(a => a.SystemId == systemId);
        }
        var total = await query.CountAsync(cancellationToken);
        var items = await Views(db, query.OrderBy(a => a.SystemId).ThenBy(a => a.Login).ThenBy(a => a.Id)
            .Skip((number - 1) * size).Take(size)).ToListAsync(cancellationToken);
        if (items.Any(Undecided))
        {
            var suggester = new PersonSuggester(await db.People.AsNoTracking()
                .Select(p => new PersonCandidate(p.Id, p.EmployeeId, p.Email, p.DisplayName, p.Status))
                .ToListAsync(cancellationToken));
            items = items.Select(a => Undecided(a) && suggester.For(a.Login) is { } p
                ? a with { Suggestion = new AccountPerson(p.EmployeeId, p.Name, p.Email, p.Status) }
                : a).ToList();
        }
        return Results.Ok(new AccountPage(items, total, number, size));
    }

    /// <summary>
    /// <c>{"personId": "..."}</c> or <c>{"employeeId": "E7"}</c> links by hand; <c>{"personId": null}</c> says "no person";
    /// <c>{"automatic": true}</c> hands the account back to email matching (S6).
    /// </summary>
    private static async Task<IResult> LinkAsync(
        Guid id, LinkRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        AuditLog audit, CancellationToken cancellationToken)
    {
        var employeeId = request.EmployeeId?.Trim();
        if (employeeId is not null
            && (employeeId.Length == 0 || employeeId.Contains('\0', StringComparison.Ordinal) || request.PersonId is not null || request.Automatic == true))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["employeeId"] = ["Send an employee ID on its own, without personId or automatic."],
            });
        }
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var account = await db.Accounts.SingleOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (account is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such account");
        }
        // The same lock a sync holds: otherwise a sync that read this account as automatic could
        // write its email match over the Admin's decision a moment later.
        await db.Systems.FromSql($"SELECT * FROM systems WHERE id = {account.SystemId} FOR UPDATE").ToListAsync(cancellationToken);
        await db.Entry(account).ReloadAsync(cancellationToken);
        var linkTo = request.PersonId;
        if (employeeId is not null)
        {
            linkTo = await db.People.Where(p => p.EmployeeId == employeeId).Select(p => (Guid?)p.Id).SingleOrDefaultAsync(cancellationToken);
            if (linkTo is null)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["employeeId"] = ["Nobody in the HR data has that employee ID."],
                });
            }
        }
        else if (linkTo is { } personId && !await db.People.AnyAsync(p => p.Id == personId, cancellationToken))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["personId"] = ["No such person."] });
        }

        string action;
        if (request.Automatic == true)
        {
            account.PersonId = null;
            account.LinkSource = null;
            await db.SaveChangesAsync(cancellationToken);
            await new AccountLinker(db).LinkByEmailAsync(account.SystemId, cancellationToken);
            action = "account.link_automatic";
        }
        else
        {
            account.PersonId = linkTo;
            account.LinkSource = AccountLinker.Manual;
            action = linkTo is null ? "account.unlinked" : "account.linked";
        }
        await db.SaveChangesAsync(cancellationToken);
        // Ids only (#52): who did it, which account, which person.
        await audit.WriteAsync(Guid.Parse(users.GetUserId(principal)!), action, "account", account.Id,
            new { account.PersonId }, cancellationToken);
        var view = await Views(db, db.Accounts.Where(a => a.Id == id)).SingleAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(view);
    }

    private static bool Undecided(AccountView a) => a.PersonId is null && a.LinkSource is null;

    private static IQueryable<AccountView> Views(AppDbContext db, IQueryable<Account> accounts) =>
        accounts.AsNoTracking().Select(a => new AccountView(
            a.Id, a.SystemId, a.ExternalId, a.Login, a.Email, a.PersonId, a.LinkSource,
            db.People.Where(p => p.Id == a.PersonId)
                .Select(p => new AccountPerson(p.EmployeeId, p.DisplayName, p.Email, p.Status)).FirstOrDefault(),
            null));
}

internal sealed record LinkRequest(Guid? PersonId, string? EmployeeId, bool? Automatic);

internal sealed record AccountPerson(string EmployeeId, string Name, string Email, string Status);

/// <param name="Suggestion">Who the login looks like, for an Admin to check. Only on accounts nobody has decided.</param>
internal sealed record AccountView(
    Guid Id, Guid SystemId, string ExternalId, string Login, string? Email, Guid? PersonId, string? LinkSource,
    AccountPerson? Person, AccountPerson? Suggestion);

internal sealed record AccountPage(IReadOnlyList<AccountView> Items, int Total, int Page, int PageSize);
