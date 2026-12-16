using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AccessReview.Core.Accounts;
using AccessReview.Tests.Database;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AccessReview.Tests.Auth;

/// <summary>The real app on a migrated test database, reached over https so Secure cookies work.</summary>
public sealed class AuthTestApp(
    TestDatabase db,
    Action<IServiceCollection>? configureServices = null,
    IEnumerable<(string Key, string Value)>? settings = null)
    : WebApplicationFactory<Program>
{
    public const string Password = "violet tractor under nine moons";

    public TestDatabase Db => db;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Production");
        builder.UseSetting("App:PublicUrl", "https://reviews.example.test");
        builder.UseWebRoot(TestWebRoot.Path);
        builder.UseSetting("ConnectionStrings:App", db.AppConnectionString);
        builder.UseSetting("App:SecondFactorKeyPath", TestSecondFactorKey.KeyPath);
        foreach (var (key, value) in settings ?? [])
        {
            builder.UseSetting(key, value);
        }
        if (configureServices is not null)
        {
            builder.ConfigureTestServices(configureServices);
        }
    }

    public HttpClient Browser() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false,
        HandleCookies = true,
    });

    /// <summary>Creates a user; with <paramref name="totp"/>, enrols TOTP and returns the authenticator key.</summary>
    public async Task<(AppUser User, string? TotpKey)> CreateUserAsync(
        string email, string role = Roles.Member, bool totp = false)
    {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = new AppUser { UserName = email, Email = email, Role = role };
        var created = await users.CreateAsync(user, Password);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        if (!totp)
        {
            return (user, null);
        }
        await users.ResetAuthenticatorKeyAsync(user);
        await users.SetTwoFactorEnabledAsync(user, true);
        return (user, await users.GetAuthenticatorKeyAsync(user));
    }

    public async Task WithUserAsync(Guid id, Func<UserManager<AppUser>, AppUser, Task> change)
    {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        await change(users, (await users.FindByIdAsync(id.ToString()))!);
    }
}

internal static class Browsing
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static Uri Url(string path) => new(path, UriKind.Relative);

    public static async Task<string> CsrfAsync(this HttpClient browser)
    {
        var body = await browser.GetFromJsonAsync<JsonElement>(Url("/api/v1/auth/csrf"), Ct);
        return body.GetProperty("token").GetString()!;
    }

    public static async Task<HttpResponseMessage> PostJsonAsync(
        this HttpClient browser, string path, object body, string? csrf)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Url(path)) { Content = JsonContent.Create(body) };
        if (csrf is not null)
        {
            request.Headers.Add("X-XSRF-TOKEN", csrf);
        }
        return await browser.SendAsync(request, Ct);
    }

    public static async Task<HttpResponseMessage> LoginAsync(this HttpClient browser, string email, string password) =>
        await browser.PostJsonAsync("/api/v1/auth/login", new { email, password }, await browser.CsrfAsync());

    /// <summary>Signs in and fails the test if that doesn't work; with a key, does the TOTP step too.</summary>
    public static async Task SignInAsync(this HttpClient browser, string email, string? totpKey = null)
    {
        using (var login = await browser.LoginAsync(email, AuthTestApp.Password))
        {
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        }
        if (totpKey is not null)
        {
            using var totp = await browser.PostJsonAsync(
                "/api/v1/auth/totp", new { code = Totp.Code(totpKey, DateTimeOffset.UtcNow) }, await browser.CsrfAsync());
            Assert.Equal(HttpStatusCode.OK, totp.StatusCode);
        }
    }

    public static async Task<HttpResponseMessage> MeAsync(this HttpClient browser) =>
        await browser.GetAsync(Url("/api/v1/auth/me"), Ct);

    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response) =>
        await response.Content.ReadFromJsonAsync<JsonElement>(Ct);

    /// <summary>The anti-forgery token bound to the signed-in user, as the SPA would get it.</summary>
    public static async Task<string> SignedInCsrfAsync(this HttpClient browser) =>
        (await (await browser.MeAsync()).JsonAsync()).GetProperty("csrfToken").GetString()!;
}

/// <summary>A clock tests can move forward, starting now or at a given moment.</summary>
public sealed class TestClock(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;

    public TestClock() : this(DateTimeOffset.UtcNow)
    {
    }

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
