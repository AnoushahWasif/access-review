using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Tests.Audit;

internal static class AuditDb
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static AppDbContext Context(TestDatabase db)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>();
        AppDbContext.Configure(options, db.AppConnectionString);
        return new AppDbContext(options.Options);
    }

    public static async Task<List<AuditEvent>> ChainAsync(TestDatabase db)
    {
        await using var context = Context(db);
        return await context.AuditEvents.AsNoTracking().OrderBy(e => e.Seq).ToListAsync(Ct);
    }

    public static async Task WriteCommittedAsync(TestDatabase db, string action, object? data = null)
    {
        await using var context = Context(db);
        await using var transaction = await context.Database.BeginTransactionAsync(Ct);
        await new AuditLog(context, TimeProvider.System).WriteAsync(null, action, "user", Guid.CreateVersion7(), data, Ct);
        await transaction.CommitAsync(Ct);
    }
}
