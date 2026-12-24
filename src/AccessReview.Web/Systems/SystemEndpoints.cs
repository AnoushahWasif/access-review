using System.Security.Claims;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.GitHub;
using AccessReview.Core.Jobs;
using AccessReview.Core.Systems;
using AccessReview.Core.Uploads;
using AccessReview.Web.Auth;
using AccessReview.Web.Uploads;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AccessReview.Web.Systems;

internal static class SystemEndpoints
{
    public static RouteGroupBuilder MapSystemEndpoints(this IEndpointRouteBuilder app)
    {
        var systems = app.MapGroup("/api/v1/systems");
        systems.MapPost("", CreateAsync).RequireAuthorization(Policies.Admin);
        systems.MapGet("", ListAsync).RequireAuthorization(Policies.AdminOrAuditor);
        systems.MapPatch("/{id:guid}", ChangeOwnerAsync).RequireAuthorization(Policies.Admin);
        systems.MapPost("/{id:guid}/import", ImportAsync)
            .RequireAuthorization(Policies.Admin)
            .RequireRateLimiting(AuthSetup.JobRateLimit);
        systems.MapPost("/{id:guid}/sync", SyncAsync)
            .RequireAuthorization(Policies.Admin)
            .RequireRateLimiting(AuthSetup.JobRateLimit);
        systems.MapGet("/{id:guid}/sync-runs", SyncRunsAsync).RequireAuthorization(Policies.AdminOrAuditor);
        return systems;
    }

    /// <summary>A CSV system, or a GitHub system for an installation of the App (S4, S5).</summary>
    private static async Task<IResult> CreateAsync(
        CreateSystemRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        AuditLog audit, CancellationToken cancellationToken)
    {
        var name = request.Name?.Trim() ?? "";
        var github = request.Kind == ConnectedSystem.GitHub;
        if (name.Length is 0 or > 100 || (request.Kind != ConnectedSystem.Csv && !github)
            || github != (request.InstallationId is > 0))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["name"] = ["Give a name of up to 100 characters and kind 'csv', or kind 'github' with the App's installationId."],
            });
        }
        if (github && await db.Systems.AnyAsync(s => s.GithubInstallationId == request.InstallationId, cancellationToken))
        {
            // Two systems for one organisation would put every grant up for review twice.
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "That GitHub installation already has a system");
        }
        if (request.OwnerUserId is { } owner
            && !await db.Users.AnyAsync(u => u.Id == owner && u.DisabledAt == null && u.Role != Roles.Auditor, cancellationToken))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["ownerUserId"] = ["The owner must be an active user who isn't an Auditor."],
            });
        }

        var system = new ConnectedSystem
        {
            Name = name,
            Kind = request.Kind!,
            OwnerUserId = request.OwnerUserId,
            GithubInstallationId = github ? request.InstallationId : null,
        };
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        db.Systems.Add(system);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } unique)
        {
            // The unique indexes decide, so two admins creating the same system at once can't both win (#83).
            return Results.Problem(statusCode: StatusCodes.Status409Conflict,
                title: unique.ConstraintName == "systems_one_per_installation"
                    ? "That GitHub installation already has a system"
                    : "A system with that name exists");
        }
        await audit.WriteAsync(Guid.Parse(users.GetUserId(principal)!), "system.created", "system", system.Id,
            new { system.Name, system.Kind }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Created($"/api/v1/systems/{system.Id}", View(system, null));
    }

    /// <summary>
    /// Changes the owner, or clears it with null. Open remediations keep the owner they were
    /// given; only those made by later closes follow the change.
    /// </summary>
    private static async Task<IResult> ChangeOwnerAsync(
        Guid id, ChangeSystemRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        AuditLog audit, CancellationToken cancellationToken)
    {
        // A missing field is Undefined, not Null, so an empty body can't clear the owner.
        var field = request.OwnerUserId;
        var parsed = Guid.Empty;
        if (field.ValueKind != JsonValueKind.Null && !(field.ValueKind == JsonValueKind.String && field.TryGetGuid(out parsed)))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["ownerUserId"] = ["Send ownerUserId: a user's id, or null for no owner."],
            });
        }
        Guid? owner = field.ValueKind == JsonValueKind.Null ? null : parsed;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var system = await db.Systems.SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (system is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such system");
        }
        if (owner is { } ownerId
            && !await db.Users.AnyAsync(u => u.Id == ownerId && u.DisabledAt == null && u.Role != Roles.Auditor, cancellationToken))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["ownerUserId"] = ["The owner must be an active user who isn't an Auditor."],
            });
        }
        var lastSync = await db.SyncRuns.Where(r => r.SystemId == id && r.Status == SyncRun.Succeeded)
            .MaxAsync(r => r.FinishedAt, cancellationToken);
        if (system.OwnerUserId == owner)
        {
            return Results.Ok(View(system, lastSync));
        }

        var from = system.OwnerUserId;
        system.OwnerUserId = owner;
        await db.SaveChangesAsync(cancellationToken);
        // Last before commit: the audit lock is held from here until the commit.
        await audit.WriteAsync(Guid.Parse(users.GetUserId(principal)!), "system.owner_changed", "system", system.Id,
            new { From = from, To = owner }, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(View(system, lastSync));
    }

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        var systems = await db.Systems.AsNoTracking().OrderBy(s => s.Name).ToListAsync(cancellationToken);
        var lastSync = await db.SyncRuns.AsNoTracking()
            .Where(r => r.Status == SyncRun.Succeeded)
            .GroupBy(r => r.SystemId)
            .Select(g => new { SystemId = g.Key, At = g.Max(r => r.FinishedAt) })
            .ToDictionaryAsync(g => g.SystemId, g => g.At, cancellationToken);
        return Results.Ok(systems.Select(s => View(s, lastSync.GetValueOrDefault(s.Id))));
    }

    private static async Task<IResult> ImportAsync(
        Guid id, HttpRequest request, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db,
        JobQueue jobs, CancellationToken cancellationToken)
    {
        var system = await db.Systems.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (system is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such system");
        }
        if (system.Kind != ConnectedSystem.Csv)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "This system syncs from GitHub, not from uploads");
        }

        var (file, error) = await UploadForm.ReadAsync(request, cancellationToken);
        if (file is null)
        {
            return error!;
        }
        return await UploadStore.QueueAsync(db, jobs, file, Upload.System, system.Id, SystemImportJob.JobKind,
            Guid.Parse(users.GetUserId(principal)!), cancellationToken);
    }

    /// <summary>Queues a GitHub fetch. One at a time per system: 409 while one is queued or running.</summary>
    private static async Task<IResult> SyncAsync(
        Guid id, ClaimsPrincipal principal, UserManager<AppUser> users, AppDbContext db, JobQueue jobs,
        CancellationToken cancellationToken)
    {
        var system = await db.Systems.AsNoTracking().SingleOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (system is null)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such system");
        }
        if (system.Kind != ConnectedSystem.GitHub)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "CSV systems sync by uploading a file");
        }

        var running = await db.SyncRuns.AnyAsync(r => r.SystemId == id && r.Status == SyncRun.Running, cancellationToken);
        // Few jobs are ever pending, so reading their payloads here is cheap.
        var pending = (await db.Jobs.AsNoTracking()
                .Where(j => j.Kind == GitHubSyncJob.JobKind && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
                .Select(j => j.Payload).ToListAsync(cancellationToken))
            .Any(payload => payload.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
        if (running || pending)
        {
            return Results.Problem(statusCode: StatusCodes.Status409Conflict, title: "A sync of this system is already queued or running");
        }

        var job = jobs.Enqueue(GitHubSyncJob.JobKind, new { systemId = id, requestedBy = Guid.Parse(users.GetUserId(principal)!) });
        await db.SaveChangesAsync(cancellationToken);
        return Results.Accepted($"/api/v1/jobs/{job.Id}", new SyncQueued(job.Id));
    }

    private static async Task<IResult> SyncRunsAsync(Guid id, AppDbContext db, CancellationToken cancellationToken)
    {
        if (!await db.Systems.AnyAsync(s => s.Id == id, cancellationToken))
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "No such system");
        }
        var runs = await db.SyncRuns.AsNoTracking().Where(r => r.SystemId == id)
            .OrderByDescending(r => r.StartedAt).Take(50).ToListAsync(cancellationToken);
        return Results.Ok(runs.Select(r =>
        {
            using var counts = JsonDocument.Parse(r.Counts);
            return new SyncRunView(r.Id, r.Source, r.Status, r.StartedAt, r.FinishedAt, counts.RootElement.Clone(), r.Error);
        }));
    }

    private static SystemView View(ConnectedSystem s, DateTimeOffset? lastSyncAt) =>
        new(s.Id, s.Name, s.Kind, s.OwnerUserId, s.CreatedAt, lastSyncAt);
}

internal sealed record SyncQueued(Guid JobId);

internal sealed record SyncRunView(
    Guid Id, string Source, string Status, DateTimeOffset StartedAt, DateTimeOffset? FinishedAt, JsonElement Counts, string? Error);

internal sealed record CreateSystemRequest(string? Name, string? Kind, Guid? OwnerUserId, long? InstallationId = null);

internal sealed record ChangeSystemRequest(JsonElement OwnerUserId);

internal sealed record SystemView(Guid Id, string Name, string Kind, Guid? OwnerUserId, DateTimeOffset CreatedAt, DateTimeOffset? LastSyncAt);
