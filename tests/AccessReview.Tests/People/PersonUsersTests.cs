using AccessReview.Core.People;
using AccessReview.Tests.Database;
using Microsoft.EntityFrameworkCore;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.People;

public sealed class PersonUsersTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly Guid _alice = Guid.CreateVersion7();
    private readonly Guid _shared = Guid.CreateVersion7();
    private readonly Guid _carol = Guid.CreateVersion7();

    private async Task<TestDatabase> StartAsync()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        await using var app = await db.OpenAsAppAsync();
        await Sql.ExecAsync(app, """
            INSERT INTO users (id, email, normalized_email, role) VALUES
                ($1, 'alice@x.test', 'ALICE@X.TEST', 'member'),
                ($2, 'shared@x.test', 'SHARED@X.TEST', 'member'),
                ($3, 'carol@x.test', 'CAROL@X.TEST', 'member')
            """, _alice, _shared, _carol);
        await Sql.ExecAsync(app, """
            INSERT INTO people (id, employee_id, email, display_name, status, user_id) VALUES
                (gen_random_uuid(), 'E1', 'ALICE@x.test', 'Alice', 'active', NULL),
                (gen_random_uuid(), 'E2', 'shared@x.test', 'Shared One', 'active', NULL),
                (gen_random_uuid(), 'E3', 'shared@x.test', 'Shared Two', 'active', NULL),
                (gen_random_uuid(), 'E4', 'old-carol@x.test', 'Carol', 'active', $1),
                (gen_random_uuid(), 'E5', 'carol@x.test', 'Carol Again', 'active', NULL),
                (gen_random_uuid(), 'E6', 'nobody@x.test', 'No Login', 'active', NULL)
            """, _carol);
        return db;
    }

    private static async Task<(int Linked, Dictionary<string, Guid?> Users)> LinkAsync(TestDatabase db)
    {
        int linked;
        await using (var context = Context(db))
        {
            linked = await new PersonUsers(context).LinkByEmailAsync(Ct);
            await context.SaveChangesAsync(Ct);
        }
        await using var read = Context(db);
        return (linked, await read.People.ToDictionaryAsync(p => p.EmployeeId, p => p.UserId, Ct));
    }

    [Fact]
    public async Task OnlyAClearMatchIsLinked()
    {
        var db = await StartAsync();

        var (linked, users) = await LinkAsync(db);

        Assert.Equal(1, linked);
        // Case doesn't matter.
        Assert.Equal(_alice, users["E1"]);
        // One email, two people: neither gets the login.
        Assert.Null(users["E2"]);
        Assert.Null(users["E3"]);
        // An existing link stays, and its login isn't handed to a second person.
        Assert.Equal(_carol, users["E4"]);
        Assert.Null(users["E5"]);
        Assert.Null(users["E6"]);
    }

    // #91: an Admin's "no HR record" outlasts the email match.
    [Fact]
    public async Task ALoginMarkedAsHavingNoPersonIsNeverMatched()
    {
        var db = await StartAsync();
        await using (var app = await db.OpenAsAppAsync())
        {
            await Sql.ExecAsync(app, "UPDATE users SET no_person = true WHERE id = $1", _alice);
        }

        var (linked, users) = await LinkAsync(db);

        Assert.Equal(0, linked);
        Assert.Null(users["E1"]);
    }

    [Fact]
    public async Task ASecondRunChangesNothing()
    {
        var db = await StartAsync();
        await LinkAsync(db);

        var (linked, users) = await LinkAsync(db);

        Assert.Equal(0, linked);
        Assert.Equal(_alice, users["E1"]);
    }
}
