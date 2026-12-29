using AccessReview.Core.Database;

namespace AccessReview.Web;

internal static class ActionTransaction
{
    /// <summary>Runs the action in a transaction, and commits it only if the answer is a success.</summary>
    public static async Task<IResult> CommitIfDoneAsync(
        this AppDbContext db, Func<Task<IResult>> action, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var result = await action();
        if (result.Succeeded())
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return result;
    }

    public static bool Succeeded(this IResult result) => result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 };
}
