using AccessReview.Core.Accounts;
using AccessReview.Core.Approvals;
using AccessReview.Core.Audit;
using AccessReview.Core.Campaigns;
using AccessReview.Core.Jobs;
using AccessReview.Core.People;
using AccessReview.Core.Remediations;
using AccessReview.Core.Reminders;
using AccessReview.Core.Systems;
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

    public DbSet<ConnectedSystem> Systems => Set<ConnectedSystem>();

    public DbSet<SyncRun> SyncRuns => Set<SyncRun>();

    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<Entitlement> Entitlements => Set<Entitlement>();

    public DbSet<Grant> Grants => Set<Grant>();

    public DbSet<Campaign> Campaigns => Set<Campaign>();

    public DbSet<CampaignSystem> CampaignSystems => Set<CampaignSystem>();

    public DbSet<CampaignItem> CampaignItems => Set<CampaignItem>();
    public DbSet<Remediation> Remediations => Set<Remediation>();

    public DbSet<Reminder> Reminders => Set<Reminder>();

    public DbSet<Approval> Approvals => Set<Approval>();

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
        builder.Entity<ConnectedSystem>().ToTable("systems");
        builder.Entity<SyncRun>(run =>
        {
            run.ToTable("sync_runs");
            run.Property(r => r.Counts).HasColumnType("jsonb");
        });
        builder.Entity<Account>().ToTable("accounts");
        builder.Entity<Entitlement>().ToTable("entitlements");
        builder.Entity<Grant>(grant =>
        {
            grant.ToTable("grants");
            // Inserted in the same SaveChanges as their accounts, entitlements and sync run.
            grant.HasOne<Account>().WithMany().HasForeignKey(g => g.AccountId);
            grant.HasOne<Entitlement>().WithMany().HasForeignKey(g => g.EntitlementId);
            grant.HasOne<SyncRun>().WithMany().HasForeignKey(g => g.FirstSeenSyncId);
            grant.HasOne<SyncRun>().WithMany().HasForeignKey(g => g.LastSeenSyncId);
            grant.HasOne<SyncRun>().WithMany().HasForeignKey(g => g.RemovedBySyncId);
        });
        builder.Entity<Campaign>(campaign =>
        {
            campaign.ToTable("campaigns");
            campaign.Property(c => c.SnapshotProblems).HasColumnType("jsonb");
        });
        builder.Entity<CampaignSystem>(system =>
        {
            system.ToTable("campaign_systems");
            system.HasKey(s => new { s.CampaignId, s.SystemId });
            system.HasOne<Campaign>().WithMany().HasForeignKey(s => s.CampaignId);
        });
        builder.Entity<CampaignItem>(item =>
        {
            item.ToTable("campaign_items");
            item.Property(i => i.HintDetails).HasColumnType("jsonb");
            item.Property(i => i.Version).HasColumnName("xmin").HasColumnType("xid").IsRowVersion();
            item.HasOne<Campaign>().WithMany().HasForeignKey(i => i.CampaignId);
        });
        builder.Entity<Remediation>(remediation =>
        {
            remediation.ToTable("remediations");
            remediation.HasOne<CampaignItem>().WithOne().HasForeignKey<Remediation>(r => r.CampaignItemId);
        });
        builder.Entity<Reminder>(reminder =>
        {
            reminder.ToTable("reminders");
            // Saved together with the job that sends it, which has to go in first.
            reminder.HasOne<Job>().WithMany().HasForeignKey(r => r.JobId);
        });
        builder.Entity<Approval>(approval =>
        {
            approval.ToTable("approvals");
            approval.Property(a => a.Details).HasColumnType("jsonb");
        });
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
