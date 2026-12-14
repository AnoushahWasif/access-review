using AccessReview.Core;
using AccessReview.Tests.Auth;
using AccessReview.Tests.Database;
using AccessReview.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AccessReview.Tests.Calendar;

public sealed class TimeZoneSettingTests(PostgresFixture postgres)
{
    [Fact]
    public async Task TheWebAppAndTheWorkerUseTheConfiguredZone()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        await using var web = new AuthTestApp(db, settings: [("App:TimeZone", "Asia/Karachi")]);
        await using var worker = new ServiceCollection().AddAccessReviewWorker(db.AppConnectionString, "Asia/Karachi")
            .BuildServiceProvider();

        Assert.Equal("Asia/Karachi", web.Services.GetRequiredService<OrgCalendar>().Zone.Id);
        Assert.Equal("Asia/Karachi", worker.GetRequiredService<OrgCalendar>().Zone.Id);
    }

    [Fact]
    public async Task UnsetIsUtcForBoth()
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        await using var web = new AuthTestApp(db);
        await using var worker = new ServiceCollection().AddAccessReviewWorker(db.AppConnectionString).BuildServiceProvider();

        Assert.Equal(TimeZoneInfo.Utc, web.Services.GetRequiredService<OrgCalendar>().Zone);
        Assert.Equal(TimeZoneInfo.Utc, worker.GetRequiredService<OrgCalendar>().Zone);
    }

    [Theory]
    [InlineData("Mars/Olympus_Mons")]
    [InlineData("Pakistan Standard Time")]
    public async Task BothRefuseToStartWithABadZone(string zone)
    {
        var db = await (await postgres.CreateDatabaseAsync()).MigrateAsync();
        using var logs = new LogCapture();
        await using var web = new AuthTestApp(
            db, services => services.AddSingleton<ILoggerProvider>(logs), [("App:TimeZone", zone)]);

        Assert.ThrowsAny<Exception>(() => web.Browser());
        // From the log, not the exception: see StartupRefusesABadPublicUrl (#43).
        Assert.Contains("App:TimeZone", logs.Errors, StringComparison.Ordinal);
        var error = Assert.Throws<InvalidOperationException>(
            () => new ServiceCollection().AddAccessReviewWorker(db.AppConnectionString, zone));
        Assert.Contains("App:TimeZone", error.Message, StringComparison.Ordinal);
    }
}
