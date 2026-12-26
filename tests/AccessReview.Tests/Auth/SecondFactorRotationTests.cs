using System.Net;
using System.Security.Cryptography;
using AccessReview.Tests.Database;
using AccessReview.Web.Accounts;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using static AccessReview.Tests.Audit.AuditDb;

namespace AccessReview.Tests.Auth;

/// <summary>#188: the second-factor key is replaced without anyone enrolling again.</summary>
public sealed class SecondFactorRotationTests(PostgresFixture postgres)
{
    private const string Email = "lead@example.test";
    private static readonly Guid Alice = Guid.CreateVersion7();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    private static AuthTestApp App(TestDatabase db, string key, params string[] oldKeys) =>
        new(db, settings: [("App:SecondFactorKeyPath", key), .. oldKeys.Select((k, i) => ($"App:OldSecondFactorKeyPaths:{i}", k))]);

    private static async Task<(int ExitCode, string Output)> ResealAsync(AuthTestApp app, params string[] extra)
    {
        await using var output = new StringWriter();
        var exitCode = await ResealSecondFactorCommand.RunAsync(app.Services, ["reseal-second-factor", .. extra], output, Ct);
        return (exitCode, output.ToString());
    }

    private static async Task<string?> StoredKeyAsync(TestDatabase db, Guid userId)
    {
        await using var connection = await db.OpenAsAppAsync();
        await using var command = new NpgsqlCommand(
            "SELECT value FROM user_tokens WHERE user_id = @id AND name = 'AuthenticatorKey'", connection);
        command.Parameters.AddWithValue("id", userId);
        return (string?)await command.ExecuteScalarAsync(Ct);
    }

    private static async Task<int> ResealedEventsAsync(TestDatabase db) =>
        (await ChainAsync(db)).Count(e => e.Action == "second_factor.resealed");

    [Fact]
    public async Task AfterResealingTheOldKeyCanGoAndTheSameAppStillSignsIn()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        var (oldKey, newKey) = (TestSecondFactorKey.Write(NewKey()), TestSecondFactorKey.Write(NewKey()));
        Guid user;
        string totp;
        var codes = new List<string>();
        await using (var before = App(db, oldKey))
        {
            var (created, enrolled) = await before.CreateUserAsync(Email, totp: true);
            (user, totp) = (created.Id, enrolled!);
            await before.WithUserAsync(user, async (users, u) =>
                codes.AddRange((await users.GenerateNewTwoFactorRecoveryCodesAsync(u, 2))!));
        }
        var sealedWithOld = await StoredKeyAsync(db, user);

        await using (var during = App(db, newKey, oldKey))
        {
            // Both kinds of secret still work before anything is moved.
            await during.WithUserAsync(user, async (users, u) =>
            {
                Assert.Equal(totp, await users.GetAuthenticatorKeyAsync(u));
                Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[0])).Succeeded);
                Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[0])).Succeeded);
            });

            var (exitCode, output) = await ResealAsync(during);

            Assert.Equal(ResealSecondFactorCommand.Ok, exitCode);
            Assert.Contains("1 stored, 1 moved", output, StringComparison.Ordinal);
            Assert.Contains("Users with recovery codes: 1.", output, StringComparison.Ordinal);
            Assert.DoesNotContain(totp, output, StringComparison.OrdinalIgnoreCase);
            var moved = await StoredKeyAsync(db, user);
            Assert.NotEqual(sealedWithOld, moved);

            // Again: nothing to do, nothing rewritten, nothing more in the audit log.
            var (_, again) = await ResealAsync(during);
            Assert.Contains("1 stored, 0 moved", again, StringComparison.Ordinal);
            Assert.Equal(moved, await StoredKeyAsync(db, user));
            Assert.Equal(1, await ResealedEventsAsync(db));
        }

        await using var after = App(db, newKey);
        using var browser = after.Browser();
        await browser.SignInAsync(Email, totp);
        await after.WithUserAsync(user, async (users, u) =>
            Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[1])).Succeeded));
    }

    [Fact]
    public async Task AKeyNothingCanOpenIsNamedAndLeftAlone()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        Guid user;
        await using (var before = App(db, TestSecondFactorKey.Write(NewKey())))
        {
            user = (await before.CreateUserAsync(Email, totp: true)).User.Id;
        }
        var stored = await StoredKeyAsync(db, user);
        // The old key was left out by mistake.
        await using var app = App(db, TestSecondFactorKey.Write(NewKey()));
        await app.CreateUserAsync("fine@example.test", totp: true);

        var (exitCode, output) = await ResealAsync(app);

        Assert.Equal(ResealSecondFactorCommand.Unreadable, exitCode);
        Assert.Contains(Email, output, StringComparison.Ordinal);
        Assert.DoesNotContain("fine@example.test", output, StringComparison.Ordinal);
        Assert.Equal(stored, await StoredKeyAsync(db, user));
        Assert.Equal(0, await ResealedEventsAsync(db));
    }

    [Fact]
    public async Task ExtraArgumentsPrintTheUsage()
    {
        await using var app = App(await (await postgres.CreateDatabaseAsync()).MigrateAsync(), TestSecondFactorKey.KeyPath);

        var (exitCode, output) = await ResealAsync(app, "--force");

        Assert.Equal((ResealSecondFactorCommand.Usage, true), (exitCode, output.StartsWith("Usage:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task StartupRefusesABadOldKey()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        using var logs = new LogCapture();
        await using var app = new AuthTestApp(
            db, services => services.AddSingleton<ILoggerProvider>(logs),
            [("App:OldSecondFactorKeyPaths:0", TestSecondFactorKey.Write(RandomNumberGenerator.GetBytes(16)))]);

        Assert.ThrowsAny<Exception>(() => app.Browser());

        Assert.Contains("App:OldSecondFactorKeyPaths", logs.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public void NewValuesUseTheCurrentKeyOnly()
    {
        var (current, old) = (NewKey(), NewKey());
        var both = new SecondFactorSecrets(current, old);

        var sealedKey = both.ProtectAuthenticatorKey("JBSWY3DPEHPK3PXP", Alice);
        var hash = both.HashRecoveryCode("AB12-CD34", Alice);

        Assert.True(both.IsSealedWithCurrentKey(sealedKey, Alice));
        Assert.Equal("JBSWY3DPEHPK3PXP", new SecondFactorSecrets(current).UnprotectAuthenticatorKey(sealedKey, Alice));
        Assert.Null(new SecondFactorSecrets(old).UnprotectAuthenticatorKey(sealedKey, Alice));
        Assert.Equal(new SecondFactorSecrets(current).HashRecoveryCode("AB12-CD34", Alice), hash);
        // An old key opens its own values, but never for another user.
        var before = new SecondFactorSecrets(old).ProtectAuthenticatorKey("JBSWY3DPEHPK3PXP", Alice);
        Assert.False(both.IsSealedWithCurrentKey(before, Alice));
        Assert.Equal("JBSWY3DPEHPK3PXP", both.UnprotectAuthenticatorKey(before, Alice));
        Assert.Null(both.UnprotectAuthenticatorKey(before, Guid.CreateVersion7()));
    }
}
