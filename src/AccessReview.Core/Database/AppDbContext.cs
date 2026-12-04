using AccessReview.Core.Accounts;
using AccessReview.Core.Audit;
using AccessReview.Core.Jobs;
using AccessReview.Core.People;
using AccessReview.Core.Uploads;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace AccessReview.Core.Database;

/// <summary>
/// EF Core over the tables the SQL migrations create (decision 17). EF never creates or changes
/// tables here; the mapping must match the migrations, which a test checks.
/// </summary>
public sealed class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityUserContext<AppUser, Guid>(options), IDataProtectionKeyContext
{
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public DbSet<Invitation> Invitations => Set<Invitation>();

    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    public DbSet<Job> Jobs => Set<Job>();

    public DbSet<Person> People => Set<Person>();

    public DbSet<Upload> Uploads => Set<Upload>();

    /// <summary>The one place the provider and naming convention are set, for the app and for tests.</summary>
    public static void Configure(DbContextOptionsBuilder options, string? connectionString)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        options.UseNpgsql(connectionString).UseSnakeCaseNamingConvention();
    }

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        // Identity's own table names, replaced with ours (decision 18).
        builder.Entity<AppUser>(user =>
        {
            user.ToTable("users");
            // No phone sign-in here, so no phone columns.
            user.Ignore(u => u.PhoneNumber);
            user.Ignore(u => u.PhoneNumberConfirmed);
        });
        builder.Entity<IdentityUserClaim<Guid>>().ToTable("user_claims");
        builder.Entity<IdentityUserLogin<Guid>>().ToTable("user_logins");
        builder.Entity<IdentityUserToken<Guid>>().ToTable("user_tokens");
        builder.Entity<DataProtectionKey>().ToTable("data_protection_keys");
        builder.Entity<Invitation>().ToTable("invitations");
        builder.Entity<AuditEvent>(audit =>
        {
            audit.ToTable("audit_events");
            audit.HasKey(e => e.Seq);
            // GENERATED ALWAYS: the database numbers events, EF must never send a value.
            audit.Property(e => e.Seq).UseIdentityAlwaysColumn();
            audit.Property(e => e.Data).HasColumnType("jsonb");
        });
        builder.Entity<Job>(job =>
        {
            job.ToTable("jobs");
            job.Property(j => j.Payload).HasColumnType("jsonb");
        });
        builder.Entity<Person>().ToTable("people");
        builder.Entity<Upload>(upload =>
        {
            upload.ToTable("uploads");
            upload.Property(u => u.Outcome).HasColumnType("jsonb");
            // Without this EF doesn't know the order: saved together, the upload could go in
            // before its job and fail the foreign key.
            upload.HasOne<Job>().WithOne().HasForeignKey<Upload>(u => u.JobId);
        });
    }
}
