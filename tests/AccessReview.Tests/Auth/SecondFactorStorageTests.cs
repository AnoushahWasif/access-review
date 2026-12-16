using System.Net;
using System.Security.Cryptography;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Database;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AccessReview.Tests.Auth;

/// <summary>#29: TOTP keys sealed and recovery codes hashed in user_tokens, with a key kept outside the database.</summary>
public sealed class SecondFactorStorageTests(PostgresFixture postgres)
{
    private const string Email = "lead@example.test";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly SecondFactorSecrets Secrets = new(RandomNumberGenerator.GetBytes(32));
    private static readonly Guid Alice = Guid.CreateVersion7();
    private static readonly Guid Bob = Guid.CreateVersion7();

    private async Task<AuthTestApp> StartAsync(string? keyPath = null, TestDatabase? db = null) =>
        new(db ?? await (await postgres.CreateDatabaseAsync()).MigrateAsync(), settings:
            keyPath is null ? null : [("App:SecondFactorKeyPath", keyPath)]);

    private static async Task<string?> StoredAsync(TestDatabase db, Guid userId, string name)
    {
        await using var connection = await db.OpenAsAppAsync();
        await using var command = new NpgsqlCommand(
            "SELECT value FROM user_tokens WHERE user_id = @id AND name = @name", connection);
        command.Parameters.AddWithValue("id", userId);
        command.Parameters.AddWithValue("name", name);
        return (string?)await command.ExecuteScalarAsync(Ct);
    }

    // As the migrator, standing in for someone with write access to the table.
    private static async Task OverwriteAsync(TestDatabase db, Guid userId, string name, string? value)
    {
        await using var connection = await db.OpenAsMigratorAsync();
        await using var command = new NpgsqlCommand(value is null
            ? "DELETE FROM user_tokens WHERE user_id = @id AND name = @name"
            : "UPDATE user_tokens SET value = @value WHERE user_id = @id AND name = @name", connection);
        command.Parameters.AddWithValue("id", userId);
        command.Parameters.AddWithValue("name", name);
        command.Parameters.AddWithValue("value", (object?)value ?? DBNull.Value);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(Ct));
    }

    /// <summary>Password, then the TOTP step with this code. Proves the second step was asked for.</summary>
    private static async Task<HttpStatusCode> SignInAsync(AuthTestApp app, string email, string code)
    {
        using var browser = app.Browser();
        using (var login = await browser.LoginAsync(email, AuthTestApp.Password))
        {
            Assert.Equal("totp_required", (await login.JsonAsync()).GetProperty("status").GetString());
        }
        using var totp = await browser.PostJsonAsync("/api/v1/auth/totp", new { code }, await browser.CsrfAsync());
        return totp.StatusCode;
    }

    [Fact]
    public async Task NeitherTheKeyNorAnyRecoveryCodeIsReadableInTheTable()
    {
        await using var app = await StartAsync();
        var (user, key) = await app.CreateUserAsync(Email, totp: true);
        var codes = new List<string>();
        await app.WithUserAsync(user.Id, async (users, u) =>
            codes.AddRange((await users.GenerateNewTwoFactorRecoveryCodesAsync(u, 10))!));

        var storedKey = await StoredAsync(app.Db, user.Id, "AuthenticatorKey");
        var storedCodes = await StoredAsync(app.Db, user.Id, "RecoveryCodes");

        Assert.StartsWith("v1:", storedKey, StringComparison.Ordinal);
        Assert.DoesNotContain(key!, storedKey!, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("v1:", storedCodes, StringComparison.Ordinal);
        Assert.All(codes, code => Assert.DoesNotContain(code, storedCodes!, StringComparison.OrdinalIgnoreCase));
        // And the app still reads them back.
        await app.WithUserAsync(user.Id, async (users, u) =>
        {
            Assert.Equal(key, await users.GetAuthenticatorKeyAsync(u));
            Assert.Equal(10, await users.CountRecoveryCodesAsync(u));
        });
        Assert.Equal(HttpStatusCode.OK, await SignInAsync(app, Email, Totp.Code(key!, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task ARecoveryCodeRedeemsOnceAndTheCountGoesDown()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, totp: true);
        await app.WithUserAsync(user.Id, async (users, u) =>
        {
            var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(u, 3))!.ToList();

            Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[1])).Succeeded);
            Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[1])).Succeeded);
            Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(u, "not-a-code")).Succeeded);
            Assert.Equal(2, await users.CountRecoveryCodesAsync(u));
            Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[0])).Succeeded);
            Assert.True((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[2])).Succeeded);
            Assert.Equal(0, await users.CountRecoveryCodesAsync(u));
        });
    }

    [Fact]
    public async Task AnotherUsersSealedKeyCopiedIntoARowIsRefused()
    {
        await using var app = await StartAsync();
        var (attacker, attackerKey) = await app.CreateUserAsync("attacker@example.test", totp: true);
        var (victim, _) = await app.CreateUserAsync(Email, totp: true);

        await OverwriteAsync(app.Db, victim.Id, "AuthenticatorKey", await StoredAsync(app.Db, attacker.Id, "AuthenticatorKey"));

        await app.WithUserAsync(victim.Id, async (users, u) => Assert.Null(await users.GetAuthenticatorKeyAsync(u)));
        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(app, Email, Totp.Code(attackerKey!, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task AnotherUsersRecoveryCodesCopiedIntoARowDontRedeem()
    {
        await using var app = await StartAsync();
        var (attacker, _) = await app.CreateUserAsync("attacker@example.test", totp: true);
        var (victim, _) = await app.CreateUserAsync(Email, totp: true);
        var codes = new List<string>();
        await app.WithUserAsync(attacker.Id, async (users, u) =>
            codes.AddRange((await users.GenerateNewTwoFactorRecoveryCodesAsync(u, 1))!));
        await app.WithUserAsync(victim.Id, async (users, u) => await users.GenerateNewTwoFactorRecoveryCodesAsync(u, 1));

        await OverwriteAsync(app.Db, victim.Id, "RecoveryCodes", await StoredAsync(app.Db, attacker.Id, "RecoveryCodes"));

        await app.WithUserAsync(victim.Id, async (users, u) =>
            Assert.False((await users.RedeemTwoFactorRecoveryCodeAsync(u, codes[0])).Succeeded));
    }

    [Fact]
    public async Task APlaintextKeyWrittenIntoTheTableIsNotUsed()
    {
        await using var app = await StartAsync();
        var (user, _) = await app.CreateUserAsync(Email, totp: true);
        var planted = new string('A', 32);

        await OverwriteAsync(app.Db, user.Id, "AuthenticatorKey", planted);

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(app, Email, Totp.Code(planted, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task WithTheKeyRowGoneTheTotpStepIsStillAskedForAndFails()
    {
        // Before #29 a user with no usable provider skipped the second step entirely.
        await using var app = await StartAsync();
        var (user, key) = await app.CreateUserAsync(Email, totp: true);

        await OverwriteAsync(app.Db, user.Id, "AuthenticatorKey", null);

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(app, Email, Totp.Code(key!, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task UnderADifferentKeyFileEnrolledUsersCantSignInWithAPasswordAlone()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        string key;
        await using (var first = await StartAsync(db: db))
        {
            var (_, enrolled) = await first.CreateUserAsync(Email, totp: true);
            key = enrolled!;
        }

        await using var replaced = await StartAsync(TestSecondFactorKey.Write(RandomNumberGenerator.GetBytes(32)), db);

        Assert.Equal(HttpStatusCode.Unauthorized, await SignInAsync(replaced, Email, Totp.Code(key, DateTimeOffset.UtcNow)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("missing")]
    [InlineData("not base64 at all")]
    [InlineData("short")]
    public async Task StartupRefusesAMissingOrBadKeyFile(string? kind)
    {
        var path = kind switch
        {
            null => "",
            "missing" => Path.Combine(Path.GetTempPath(), $"no-such-{Guid.NewGuid():N}.key"),
            "short" => TestSecondFactorKey.Write(RandomNumberGenerator.GetBytes(16)),
            _ => TestSecondFactorKey.WriteText(kind),
        };
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        using var logs = new LogCapture();
        await using var app = new AuthTestApp(
            db, services => services.AddSingleton<ILoggerProvider>(logs), [("App:SecondFactorKeyPath", path)]);

        Assert.ThrowsAny<Exception>(() => app.Browser());

        Assert.Contains("App:SecondFactorKeyPath", logs.Errors, StringComparison.Ordinal);
    }

    [Fact]
    public void AKeyRoundTripsForItsUserOnly()
    {
        var sealedKey = Secrets.ProtectAuthenticatorKey("JBSWY3DPEHPK3PXP", Alice);

        Assert.Equal("JBSWY3DPEHPK3PXP", Secrets.UnprotectAuthenticatorKey(sealedKey, Alice));
        Assert.Null(Secrets.UnprotectAuthenticatorKey(sealedKey, Bob));
        Assert.Null(new SecondFactorSecrets(RandomNumberGenerator.GetBytes(32)).UnprotectAuthenticatorKey(sealedKey, Alice));
        // A fresh nonce each time, so the same key never seals to the same text.
        Assert.NotEqual(sealedKey, Secrets.ProtectAuthenticatorKey("JBSWY3DPEHPK3PXP", Alice));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("JBSWY3DPEHPK3PXP")]
    [InlineData("v1:")]
    [InlineData("v1:not base64!")]
    [InlineData("v1:AAAA")]
    [InlineData("v2:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public void AnythingNotSealedByThisKeyReadsAsNoKey(string? stored) =>
        Assert.Null(Secrets.UnprotectAuthenticatorKey(stored, Alice));

    [Fact]
    public void ATamperedSealIsRefused()
    {
        var sealedKey = Secrets.ProtectAuthenticatorKey("JBSWY3DPEHPK3PXP", Alice);
        var bytes = Convert.FromBase64String(sealedKey[3..]);
        bytes[^1] ^= 1;

        Assert.Null(Secrets.UnprotectAuthenticatorKey("v1:" + Convert.ToBase64String(bytes), Alice));
    }

    [Fact]
    public void RecoveryCodeHashesDependOnTheUserAndTheKey()
    {
        Assert.Equal(Secrets.HashRecoveryCode("AB12-CD34", Alice), Secrets.HashRecoveryCode("AB12-CD34", Alice));
        Assert.NotEqual(Secrets.HashRecoveryCode("AB12-CD34", Alice), Secrets.HashRecoveryCode("AB12-CD34", Bob));
        Assert.NotEqual(Secrets.HashRecoveryCode("AB12-CD34", Alice),
            new SecondFactorSecrets(RandomNumberGenerator.GetBytes(32)).HashRecoveryCode("AB12-CD34", Alice));
        Assert.Empty(SecondFactorSecrets.RecoveryCodeHashes("AB12-CD34;EF56-GH78"));
        Assert.Throws<InvalidOperationException>(() => Secrets.HashRecoveryCode("AB12-CD34", Guid.Empty));
    }

    [Fact]
    public void AKeyFileWithATrailingNewlineLoads()
    {
        var path = TestSecondFactorKey.WriteText(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)) + "\n");

        var secrets = SecondFactorSecrets.Load(path);

        Assert.Equal("x", secrets.UnprotectAuthenticatorKey(secrets.ProtectAuthenticatorKey("x", Alice), Alice));
    }
}
