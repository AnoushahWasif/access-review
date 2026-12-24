using System.Text.Json;
using System.Text.RegularExpressions;
using AccessReview.Core.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Audit;

/// <summary>Appends to the hash-chained audit log, inside the caller's transaction (decision 9).</summary>
public sealed partial class AuditLog(AppDbContext db, TimeProvider time)
{
    private static readonly JsonSerializerOptions DataJson = new(JsonSerializerDefaults.Web);

    /// <param name="data">Serialised to a JSON object with camelCase names; whole numbers only.</param>
    public async Task<AuditEvent> WriteAsync(
        Guid? actorUserId, string action, string targetType, Guid? targetId, object? data,
        CancellationToken cancellationToken)
    {
        // The same rules as the table's CHECKs, so a bad call fails here and not as a database
        // error that has already aborted the caller's transaction.
        if (!ActionPattern().IsMatch(action ?? ""))
        {
            throw new ArgumentException("Actions look like 'user.role_changed'.", nameof(action));
        }
        if (!TargetTypePattern().IsMatch(targetType ?? ""))
        {
            throw new ArgumentException("Target types look like 'user'.", nameof(targetType));
        }
        var canonical = AuditHash.CanonicalData(JsonSerializer.Serialize(data ?? new { }, DataJson));
        using (var parsed = JsonDocument.Parse(canonical))
        {
            // The log can never be edited, so personal data put in it can never be erased (#52).
            // Events name people by id; the audit page looks the email up when it's read.
            if (HasEmailField(parsed.RootElement))
            {
                throw new ArgumentException("Audit data refers to people by id, never by email.", nameof(data));
            }
        }
        // Held until the caller commits: the next writer reads this event's hash only once it's
        // committed, so the chain stays one line however many requests write at once.
        await LockAsync(cancellationToken);
        var prev = await db.AuditEvents.OrderByDescending(e => e.Seq).Select(e => e.Hash)
            .FirstOrDefaultAsync(cancellationToken) ?? AuditHash.Genesis();

        var e = new AuditEvent
        {
            Id = Guid.CreateVersion7(),
            At = AuditHash.Truncate(time.GetUtcNow()),
            ActorUserId = actorUserId,
            Action = action!,
            TargetType = targetType!,
            TargetId = targetId,
            Data = canonical,
            PrevHash = prev,
        };
        e.Hash = AuditHash.Compute(e);
        db.AuditEvents.Add(e);
        await db.SaveChangesAsync(cancellationToken);
        return e;
    }

    /// <summary>
    /// Takes the lock every audit write holds until its transaction commits. Every change writes its event under
    /// it, so once a caller holds it nothing else commits, and it can check what changed before writing (#112).
    /// Taking it again in the same transaction, as <see cref="WriteAsync"/> does, returns at once.
    /// </summary>
    public async Task LockAsync(CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "Write audit events inside the transaction that makes the change, so neither can commit without the other.");
        }
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(7301946207215316)", cancellationToken);
    }

    private static bool HasEmailField(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Any(p =>
            p.Name.Contains("email", StringComparison.OrdinalIgnoreCase) || HasEmailField(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Any(HasEmailField),
        _ => false,
    };

    [GeneratedRegex(@"^[a-z][a-z0-9_.]{0,99}\z")]
    private static partial Regex ActionPattern();

    [GeneratedRegex(@"^[a-z][a-z_]{0,49}\z")]
    private static partial Regex TargetTypePattern();
}
