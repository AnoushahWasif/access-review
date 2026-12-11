using System.Text.Json;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Web.Audit;

internal static class AuditEndpoints
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private const string UserTarget = "user";

    public static RouteGroupBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        var audit = app.MapGroup("/api/v1/audit-events").RequireAuthorization(Policies.AdminOrAuditor);
        audit.MapGet("", ListAsync);
        audit.MapGet("/verify", VerifyAsync);
        return audit;
    }

    /// <summary>Newest first. <paramref name="before"/> is the last seq of the previous page.</summary>
    private static async Task<IResult> ListAsync(
        AppDbContext db, long? before = null, int? limit = null, string? targetType = null, Guid? targetId = null,
        CancellationToken cancellationToken = default)
    {
        var size = limit ?? DefaultPageSize;
        if (size is < 1 or > MaxPageSize || before is < 1)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["limit"] = [$"limit is 1 to {MaxPageSize}, and before is a seq from a previous page."],
            });
        }

        var query = db.AuditEvents.AsNoTracking();
        if (before is { } seq)
        {
            query = query.Where(e => e.Seq < seq);
        }
        if (targetType is not null)
        {
            query = query.Where(e => e.TargetType == targetType);
        }
        if (targetId is not null)
        {
            query = query.Where(e => e.TargetId == targetId);
        }
        var page = await query.OrderByDescending(e => e.Seq).Take(size).ToListAsync(cancellationToken);

        // Looked up when read, never stored: the log stays free of personal data it could never
        // erase, and an email can't change after the account is made.
        var ids = page.Select(e => e.ActorUserId)
            .Concat(page.Where(e => e.TargetType == UserTarget).Select(e => e.TargetId))
            .OfType<Guid>().Distinct().ToList();
        var emails = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Email, cancellationToken);
        return Results.Ok(page.Select(e => View(e, emails)));
    }

    private static async Task<IResult> VerifyAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var report = await AuditChain.VerifyAsync(db, cancellationToken);
        return Results.Ok(new ChainView(
            report.Valid, report.Checked, report.HeadSeq, Convert.ToHexStringLower(report.HeadHash), report.BrokenAt));
    }

    private static AuditEventView View(AuditEvent e, Dictionary<Guid, string?> emails)
    {
        using var data = JsonDocument.Parse(e.Data);
        return new AuditEventView(e.Seq, e.Id, e.At, e.ActorUserId, Email(e.ActorUserId), e.Action, e.TargetType, e.TargetId,
            e.TargetType == UserTarget ? Email(e.TargetId) : null, data.RootElement.Clone(), Convert.ToHexStringLower(e.Hash));

        string? Email(Guid? id) => id is { } known ? emails.GetValueOrDefault(known) : null;
    }
}

internal sealed record AuditEventView(
    long Seq, Guid Id, DateTimeOffset At, Guid? ActorUserId, string? ActorEmail, string Action, string TargetType,
    Guid? TargetId, string? TargetEmail, JsonElement Data, string Hash);

internal sealed record ChainView(bool Valid, int Checked, long? HeadSeq, string HeadHash, ChainBreak? BrokenAt);
