using AccessReview.Core.Accounts;
using AccessReview.Core.Database;
using AccessReview.Tests.Database;
using AccessReview.Web;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AccessReview.Tests.Accounts;

public sealed class IdentityStoreTests(PostgresFixture postgres)
{
    private const string GoodPassword = "violet tractor under nine moons";

    private async Task<TestDatabase> NewDatabaseAsync() => await (await postgres.CreateDatabaseAsync()).MigrateAsync();

    // The same registration the web app uses, against the app role.
    private static ServiceProvider Services(TestDatabase db) =>
        new ServiceCollection().AddLogging()
            .AddAccessReviewIdentity(_ => db.AppConnectionString, _ => Auth.TestSecondFactorKey.KeyPath)
            .BuildServiceProvider();

    [Fact]
    public async Task EveryMappedPropertyHasAColumnInTheMigratedSchema()
    {
        var db = await NewDatabaseAsync();
        await using var services = Services(db);
        await using var scope = services.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var columns = new HashSet<string>();
        await using (var owner = await db.OpenAsMigratorAsync())
        await using (var command = new NpgsqlCommand(
            // pg_attribute, not information_schema: it lists system columns too, such as the xmin used as a row version.
            """
            SELECT c.relname || '.' || a.attname FROM pg_attribute a
            JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname = 'public' AND NOT a.attisdropped
            """, owner))
        await using (var reader = await command.ExecuteReaderAsync(TestContext.Current.CancellationToken))
        {
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                columns.Add(reader.GetString(0));
            }
        }

        var missing = new List<string>();
        foreach (var entity in context.Model.GetEntityTypes())
        {
            var table = entity.GetTableName();
            if (table is null)
            {
                continue;
            }
            var store = StoreObjectIdentifier.Table(table, entity.GetSchema());
            missing.AddRange(entity.GetProperties()
                .Select(p => $"{table}.{p.GetColumnName(store)}")
                .Where(c => !columns.Contains(c)));
        }

        Assert.Contains("users", context.Model.GetEntityTypes().Select(e => e.GetTableName()));
        Assert.Empty(missing);
    }

    [Fact]
    public async Task UserRoundTripsThroughTheIdentityStore()
    {
        await using var services = Services(await NewDatabaseAsync());
        var userId = Guid.Empty;

        await using (var scope = services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var user = new AppUser { UserName = "lead@example.test", Email = "lead@example.test", Role = Roles.Admin };
            AssertSucceeded(await users.CreateAsync(user, GoodPassword));
            // Exercise the token and claim tables through the app role too.
            AssertSucceeded(await users.ResetAuthenticatorKeyAsync(user));
            AssertSucceeded(await users.ResetAuthenticatorKeyAsync(user));
            Assert.Equal(10, (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, 10))!.Count());
            AssertSucceeded(await users.AddClaimAsync(user, new System.Security.Claims.Claim("team", "security")));
            userId = user.Id;
        }

        await using (var scope = services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            var found = await users.FindByEmailAsync("LEAD@example.test");

            Assert.NotNull(found);
            Assert.Equal(userId, found.Id);
            Assert.Equal(7, found.Id.Version);
            Assert.Equal(Roles.Admin, found.Role);
            Assert.True(await users.CheckPasswordAsync(found, GoodPassword));
            Assert.False(await users.CheckPasswordAsync(found, GoodPassword + "x"));
            Assert.NotNull(await users.GetAuthenticatorKeyAsync(found));
            Assert.Equal(10, await users.CountRecoveryCodesAsync(found));
        }
    }

    [Fact]
    public async Task FiveFailuresLockTheAccountForFifteenMinutes()
    {
        await using var services = Services(await NewDatabaseAsync());
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = "dev@example.test", Email = "dev@example.test" };
        AssertSucceeded(await users.CreateAsync(user, GoodPassword));

        for (var i = 0; i < 4; i++)
        {
            await users.AccessFailedAsync(user);
        }
        Assert.False(await users.IsLockedOutAsync(user));
        await users.AccessFailedAsync(user);

        Assert.True(await users.IsLockedOutAsync(user));
        var lockedFor = (await users.GetLockoutEndDateAsync(user))!.Value - DateTimeOffset.UtcNow;
        Assert.InRange(lockedFor, TimeSpan.FromMinutes(14), TimeSpan.FromMinutes(15));
    }

    [Theory]
    [InlineData("short pass1", "PasswordTooShort")]
    [InlineData("abababababab", "PasswordRequiresUniqueChars")]
    [InlineData("qwerty123456", "PasswordTooCommon")]
    [InlineData("QWERTY123456", "PasswordTooCommon")]
    [InlineData("Alice.Smith likes green tea", "PasswordContainsEmail")]
    public async Task WeakPasswordsAreRefusedWithAReason(string password, string expectedCode)
    {
        await using var services = Services(await NewDatabaseAsync());
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();

        var result = await users.CreateAsync(
            new AppUser { UserName = "alice.smith@example.test", Email = "alice.smith@example.test" }, password);

        Assert.Contains(expectedCode, result.Errors.Select(e => e.Code));
    }

    [Fact]
    public async Task OverlongPasswordsAreRefused()
    {
        await using var services = Services(await NewDatabaseAsync());
        await using var scope = services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var password = string.Concat(Enumerable.Repeat("violet tractor ", 9));

        var result = await users.CreateAsync(new AppUser { UserName = "x@example.test", Email = "x@example.test" }, password);

        Assert.Equal("PasswordTooLong", Assert.Single(result.Errors).Code);
    }

    [Fact]
    public void CommonListIsLoadedAndCaseInsensitive()
    {
        Assert.True(PasswordRules.IsCommon("1qaz2wsx3edc"));
        Assert.True(PasswordRules.IsCommon("1QAZ2WSX3EDC"));
        Assert.False(PasswordRules.IsCommon(GoodPassword));
    }

    private static void AssertSucceeded(IdentityResult result) =>
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => $"{e.Code}: {e.Description}")));
}
