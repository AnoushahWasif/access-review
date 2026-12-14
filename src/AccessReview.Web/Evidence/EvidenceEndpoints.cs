using System.Security.Claims;
using AccessReview.Core;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Evidence;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;

namespace AccessReview.Web.Evidence;

internal static class EvidenceEndpoints
{
    public static RouteHandlerBuilder MapEvidenceEndpoints(this IEndpointRouteBuilder app) =>
        app.MapGet("/api/v1/campaigns/{id:guid}/evidence", ExportAsync).RequireAuthorization(Policies.AdminOrAuditor);

    /// <summary>A GET that writes an audit event: who took the evidence, and when, is itself evidence.</summary>
    private static async Task<IResult> ExportAsync(
        Guid id, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, AuditLog audit, OrgCalendar calendar,
        HttpContext http, CancellationToken cancellationToken)
    {
        var me = Guid.Parse(users.GetUserId(principal)!);
        var export = await new EvidencePack(db, audit, calendar).ExportAsync(id, me, cancellationToken);
        switch (export.Status)
        {
            case EvidenceStatus.NotFound:
                return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such campaign");
            case EvidenceStatus.NotClosed:
                return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "Only a closed campaign has evidence",
                    detail: "Close the campaign first; until then its decisions can still change.");
            default:
                // Names, emails and who holds admin where: never left in a shared cache.
                http.Response.Headers.CacheControl = "no-store";
                return Results.File(export.Zip, "application/zip", export.FileName);
        }
    }
}
