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

    private static async Task<IResult> ListAsync(
        AppDbContext db, bool? unlinked = null, Guid? systemId = null, int? page = null, int? pageSize = null,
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
        if (systemId is not null)
        {
            query = query.Where(a => a.SystemId == systemId);
        }
        var total = await query.CountAsync(cancellationToken);
        var items = await query.OrderBy(a => a.SystemId).ThenBy(a => a.Login)
            .Skip((number - 1) * size).Take(size)
            .Select(a => new AccountView(a.Id, a.SystemId, a.ExternalId, a.Login, a.Email, a.PersonId, a.LinkSource))
            .ToListAsync(cancellationToken);
        return Results.Ok(new AccountPage(items, total, number, size));
    }

    /// <summary>
    /// <c>{"personId": "..."}</c> links by hand; <c>{"personId": null}</c> says "no person";
    /// <c>{"automatic": true}</c> hands the account back to email matching (S6).
    /// </summary>
    private static async Task<IResult> LinkAsync(
        Guid id, LinkRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        AuditLog audit, CancellationToken cancellationToken)
    {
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
        if (request.PersonId is { } personId && !await db.People.AnyAsync(p => p.Id == personId, cancellationToken))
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
            account.PersonId = request.PersonId;
            account.LinkSource = AccountLinker.Manual;
            action = request.PersonId is null ? "account.unlinked" : "account.linked";
        }
        await db.SaveChangesAsync(cancellationToken);
        // Ids only (#52): who did it, which account, which person.
        await audit.WriteAsync(Guid.Parse(users.GetUserId(principal)!), action, "account", account.Id,
            new { account.PersonId }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(new AccountView(account.Id, account.SystemId, account.ExternalId, account.Login, account.Email, account.PersonId, account.LinkSource));
    }
}

internal sealed record LinkRequest(Guid? PersonId, bool? Automatic);

internal sealed record AccountView(Guid Id, Guid SystemId, string ExternalId, string Login, string? Email, Guid? PersonId, string? LinkSource);

internal sealed record AccountPage(IReadOnlyList<AccountView> Items, int Total, int Page, int PageSize);
