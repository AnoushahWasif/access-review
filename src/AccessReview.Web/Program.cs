using AccessReview.Core.Database;
using AccessReview.Web;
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

var app = builder.Build();

app.UseSecurityHeaders();
if (!app.Environment.IsDevelopment())
{
    // Outside development, errors are problem details with a trace id and nothing else.
    app.UseExceptionHandler();
    app.UseHsts();
}
app.UseStatusCodePages();

// Liveness only: no checks run, so it says nothing about the database or config.
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });

await app.RunAsync();
return 0;
