using AccessReview.Core;
using AccessReview.Core.Audit;
using AccessReview.Core.Database;
using AccessReview.Core.Jobs;
using AccessReview.Web;
using AccessReview.Web.Accounts;
using AccessReview.Web.Approvals;
using AccessReview.Web.Audit;
using AccessReview.Web.Auth;
using AccessReview.Web.Campaigns;
using AccessReview.Web.Evidence;
using AccessReview.Web.Jobs;
using AccessReview.Web.People;
using AccessReview.Web.Remediations;
using AccessReview.Web.Reviews;
using AccessReview.Web.Systems;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

if (args is ["migrate"])
{
    return await MigrateCommand.RunAsync(
        builder.Configuration, MigrationScripts.Embedded(), Console.Out, CancellationToken.None);
}

builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();
builder.Services.AddAccessReviewIdentity(
    provider => provider.GetRequiredService<IConfiguration>().GetConnectionString("App"),
    provider => provider.GetRequiredService<IOptions<AppSettings>>().Value.SecondFactorKeyPath,
    provider => provider.GetRequiredService<IOptions<AppSettings>>().Value.OldSecondFactorKeyPaths);
builder.Services.AddAccessReviewAuth();
builder.Services.AddCompanySignIn(builder.Configuration);
builder.Services.AddOptions<DatabaseSettings>()
    .Configure<IConfiguration>((settings, configuration) => settings.App = configuration.GetConnectionString("App"))
    .Validate(settings => !string.IsNullOrWhiteSpace(settings.App), "ConnectionStrings:App is not set.")
    .ValidateOnStart();
builder.Services.AddOptions<AppSettings>()
    .BindConfiguration("App")
    .Validate(settings => PublicUrl.IsValid(settings.PublicUrl, builder.Environment.IsDevelopment()),
        "App:PublicUrl must be an absolute https URL with no query or fragment.")
    .Validate(settings => OrgCalendar.FindZone(settings.TimeZone) is not null,
        "App:TimeZone must be an IANA time zone id such as Europe/London, or unset for UTC.")
    .Validate(settings => AppSettings.IsValidSecondFactorKey(settings.SecondFactorKeyPath),
        "App:SecondFactorKeyPath must name a readable file holding 32 random bytes in base64 (scripts/dev-cert.sh writes one for local runs).")
    .Validate(settings => settings.OldSecondFactorKeyPaths.All(AppSettings.IsValidSecondFactorKey),
        "App:OldSecondFactorKeyPaths must list readable files, each holding 32 random bytes in base64. Leave it out when no key is being replaced.")
    .Validate(settings => string.IsNullOrWhiteSpace(settings.AnchorDirectory) || Directory.Exists(settings.AnchorDirectory),
        "App:AnchorDirectory must be an existing folder, the same one the worker writes to. Leave it out to keep no copies.")
    .Validate(settings => ProxyHeaders.IsValid(settings.TrustedProxies),
        "App:TrustedProxies must list proxy IP addresses or CIDR networks such as 10.0.0.0/24. A /0 network would trust every client.")
    .ValidateOnStart();
builder.Services.AddSingleton(provider => new OrgCalendar(
    OrgCalendar.FindZone(provider.GetRequiredService<IOptions<AppSettings>>().Value.TimeZone)!,
    provider.GetRequiredService<TimeProvider>()));
builder.Services.AddScoped<InvitationService>();
builder.Services.AddScoped<TotpResetService>();
builder.Services.AddScoped<AuditLog>();
builder.Services.AddScoped<JobQueue>();
builder.Services.AddScoped<CampaignActions>();
builder.Services.AddScoped<ApprovalGate>();
builder.Services.AddScoped<UserActions>();
builder.Services.AddSpaHosting();

var app = builder.Build();

if (args is ["bootstrap-admin", ..])
{
    return await BootstrapAdminCommand.RunAsync(app.Services, args, Console.Out, CancellationToken.None);
}
if (args is ["reset-totp", ..])
{
    return await ResetTotpCommand.RunAsync(app.Services, args, Console.Out, CancellationToken.None);
}
if (args is ["reseal-second-factor", ..])
{
    return await ResealSecondFactorCommand.RunAsync(app.Services, args, Console.Out, CancellationToken.None);
}

SecretFile.WarnIfShared(app.Logger, builder.Configuration["App:SecondFactorKeyPath"], "App:SecondFactorKeyPath");
foreach (var oldKey in builder.Configuration.GetSection("App:OldSecondFactorKeyPaths").Get<string[]>() ?? [])
{
    SecretFile.WarnIfShared(app.Logger, oldKey, "App:OldSecondFactorKeyPaths");
}
SecretFile.WarnIfShared(app.Logger, builder.Configuration["Sso:ClientSecretPath"], "Sso:ClientSecretPath");
SecretFile.WarnIfShared(app.Logger, builder.Configuration["Kestrel:Certificates:Default:KeyPath"], "Kestrel:Certificates:Default:KeyPath");

// First, so everything after it (HSTS, the rate limits, logs) sees the real client and scheme.
app.UseTrustedProxyHeaders(builder.Configuration.GetSection(ProxyHeaders.Setting).Get<string[]>());
app.UseSecurityHeaders();
if (!app.Environment.IsDevelopment())
{
    // Outside development, errors are problem details with a trace id and nothing else.
    app.UseExceptionHandler();
    app.UseHsts();
}
app.UseStatusCodePages();
app.UseSpaFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseCsrfProtection();

// Liveness only: no checks run, so it says nothing about the database or config.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
app.MapAuthEndpoints();
app.MapInvitationEndpoints();
app.MapUserEndpoints();
app.MapAuditEndpoints();
app.MapPeopleEndpoints();
app.MapJobEndpoints();
app.MapSystemEndpoints();
app.MapAccountEndpoints();
app.MapCampaignEndpoints();
app.MapReviewEndpoints();
app.MapRemediationEndpoints();
app.MapEvidenceEndpoints();
app.MapApprovalEndpoints();
app.MapSpaFallback();

await app.RunAsync();
return 0;
