using AccessReview.Web;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks();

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

app.Run();
