using AccessReview.Core.Database;
using AccessReview.Web;
using AccessReview.Web.Auth;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

if (args is ["migrate"])
{
    return await MigrateCommand.RunAsync(
        builder.Configuration, MigrationScripts.Embedded(), Console.Out, CancellationToken.None);
}

builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();
builder.Services.AddAccessReviewIdentity(
    provider => provider.GetRequiredService<IConfiguration>().GetConnectionString("App"));
builder.Services.AddAccessReviewAuth();
builder.Services.AddOptions<DatabaseSettings>()
    .Configure<IConfiguration>((settings, configuration) => settings.App = configuration.GetConnectionString("App"))
    .Validate(settings => !string.IsNullOrWhiteSpace(settings.App), "ConnectionStrings:App is not set.")
    .ValidateOnStart();

var app = builder.Build();

app.UseSecurityHeaders();
if (!app.Environment.IsDevelopment())
{
    // Outside development, errors are problem details with a trace id and nothing else.
    app.UseExceptionHandler();
    app.UseHsts();
}
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();
app.UseCsrfProtection();

// Liveness only: no checks run, so it says nothing about the database or config.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapAuthEndpoints();

await app.RunAsync();
return 0;
