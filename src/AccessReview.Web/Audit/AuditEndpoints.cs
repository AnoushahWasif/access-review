using System.Text.Json;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Web.Auth;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AccessReview.Web.Audit;

internal static class AuditEndpoints
{
    private const int DefaultPageSize = 50;
    private const int MaxPageSize = 200;
    private const string UserTarget = "user";
    private const string InvitationTarget = "invitation";

    /// <summary>The data fields that hold user ids, by action. Other fields are never looked up.</summary>
    private static readonly Dictionary<string, string[]> UserIdFields = new()
    {
        ["system.owner_changed"] = ["from", "to"],
        ["campaign_item.reassigned"] = ["from", "to", "approvedBy"],
        ["campaign.closed"] = ["approvedBy"],
        ["invitation.accepted"] = ["userId"],
        ["invitation.created"] = ["approvedBy"],
        ["user.role_changed"] = ["approvedBy"],
        ["user.enabled"] = ["approvedBy"],
        ["approval.requested"] = ["from", "to"],
        ["approval.approved"] = ["requestedBy"],
        ["approval.rejected"] = ["requestedBy"],
    };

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
        var page = (await query.OrderByDescending(e => e.Seq).Take(size).ToListAsync(cancellationToken))
            .Select(e => (Event: e, Data: Parse(e.Data))).ToList();

        // Looked up when read, never stored: the log stays free of personal data it could never
        // erase, and an email can't change after the account is made.
        var ids = page.Select(p => p.Event.ActorUserId)
            .Concat(page.Where(p => p.Event.TargetType == UserTarget).Select(p => p.Event.TargetId))
            .Concat(page.SelectMany(p => DataUserIds(p.Event.Action, p.Data).Select(d => (Guid?)d.Id)))
            .OfType<Guid>().Distinct().ToList();
        var emails = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.Email, cancellationToken);
        var invitationIds = page.Where(p => p.Event.TargetType == InvitationTarget).Select(p => p.Event.TargetId)
            .OfType<Guid>().Distinct().ToList();
        var invited = await db.Invitations.AsNoTracking().Where(i => invitationIds.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, i => (string?)i.Email, cancellationToken);
        return Results.Ok(page.Select(p => View(p.Event, p.Data, emails, invited)));
    }

    private static IEnumerable<(string Field, Guid Id)> DataUserIds(string action, JsonElement data)
    {
        if (!UserIdFields.TryGetValue(action, out var fields) || data.ValueKind != JsonValueKind.Object)
        {
            yield break;
        }
        foreach (var field in fields)
        {
            if (data.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var id))
            {
                yield return (field, id);
            }
        }
    }

    private static JsonElement Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private static async Task<IResult> VerifyAsync(
        AppDbContext db, IOptions<AppSettings> settings, CancellationToken cancellationToken)
    {
        var directory = settings.Value.AnchorDirectory;
        var saved = string.IsNullOrWhiteSpace(directory) ? null : new AuditAnchors(directory).Read();
        var (report, anchors) = await AuditChain.VerifyAsync(db, saved ?? [], cancellationToken);
        return Results.Ok(new ChainView(
            report.Valid && anchors.Problems.Count == 0, report.Checked, report.HeadSeq,
            Convert.ToHexStringLower(report.HeadHash), report.BrokenAt,
            saved is null ? null : new AnchorsView(anchors.Matching, anchors.Latest?.Seq, anchors.Latest?.At, anchors.Problems)));
    }

    private static AuditEventView View(
        AuditEvent e, JsonElement data, Dictionary<Guid, string?> emails, Dictionary<Guid, string?> invited)
    {
        var dataEmails = DataUserIds(e.Action, data)
            .Select(d => (d.Field, Email: Email(d.Id))).Where(d => d.Email is not null)
            .ToDictionary(d => d.Field, d => d.Email!);
        return new AuditEventView(e.Seq, e.Id, e.At, e.ActorUserId, Email(e.ActorUserId), e.Action, e.TargetType, e.TargetId,
            TargetEmail(), data, dataEmails, Convert.ToHexStringLower(e.Hash));

        string? Email(Guid? id) => id is { } known ? emails.GetValueOrDefault(known) : null;

        string? TargetEmail() => e.TargetType switch
        {
            UserTarget => Email(e.TargetId),
            InvitationTarget when e.TargetId is { } id => invited.GetValueOrDefault(id),
            _ => null,
        };
    }
}

internal sealed record AuditEventView(
    long Seq, Guid Id, DateTimeOffset At, Guid? ActorUserId, string? ActorEmail, string Action, string TargetType,
    Guid? TargetId, string? TargetEmail, JsonElement Data, IReadOnlyDictionary<string, string> DataEmails, string Hash);

/// <param name="Valid">The chain is whole, and every hash saved outside the database is still in it.</param>
/// <param name="Anchors">Null when no hashes are saved outside the database (App:AnchorDirectory).</param>
internal sealed record ChainView(
    bool Valid, int Checked, long? HeadSeq, string HeadHash, ChainBreak? BrokenAt, AnchorsView? Anchors);

internal sealed record AnchorsView(int Matching, long? LatestSeq, DateTimeOffset? LatestAt, IReadOnlyList<AnchorProblem> Problems);
