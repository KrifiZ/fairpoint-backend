using FairPoint.Api.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace FairPoint.Api.Data;

public class AppDbContext(DbContextOptions<AppDbContext> options)
    : IdentityDbContext<User, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<OneTimeCode> OneTimeCodes => Set<OneTimeCode>();
    public DbSet<Argument> Arguments => Set<Argument>();
    public DbSet<RecordingChunk> RecordingChunks => Set<RecordingChunk>();
    public DbSet<Transcript> Transcripts => Set<Transcript>();
    public DbSet<Result> Results => Set<Result>();
    public DbSet<CourtCase> CourtCases => Set<CourtCase>();
    public DbSet<Vote> Votes => Set<Vote>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<NotificationSettings> NotificationSettings => Set<NotificationSettings>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<ProcessedStripeEvent> ProcessedStripeEvents => Set<ProcessedStripeEvent>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        base.OnModelCreating(b);

        b.Entity<Argument>(e =>
        {
            e.HasIndex(x => new { x.OwnerId, x.CreatedAt });
            e.Property(x => x.Status).HasConversion<string>();
            e.Property(x => x.Source).HasConversion<string>();
            e.HasOne<User>().WithMany().HasForeignKey(x => x.OwnerId);
            // Deleted arguments are invisible everywhere except the quota count, which asks for them on purpose.
            e.HasQueryFilter(x => x.DeletedAt == null);
        });
        b.Entity<RecordingChunk>().HasKey(x => new { x.ArgumentId, x.Seq });
        b.Entity<Transcript>().HasKey(x => x.ArgumentId);
        b.Entity<Result>().HasKey(x => x.ArgumentId);

        b.HasSequence<int>("case_no_seq");
        b.Entity<CourtCase>(e =>
        {
            e.Property(x => x.CaseNo).HasDefaultValueSql("nextval('case_no_seq')");
            e.HasIndex(x => x.CaseNo).IsUnique();
            e.HasIndex(x => x.ShareToken).IsUnique();
            e.Property(x => x.Status).HasConversion<string>();
            // Deleting an argument deletes its court case too.
            e.HasOne<Argument>().WithMany().HasForeignKey(x => x.ArgumentId).OnDelete(DeleteBehavior.Cascade);
        });
        // One vote per account, final: the PK enforces it and there is no update endpoint.
        b.Entity<Vote>(e =>
        {
            e.HasKey(x => new { x.CaseId, x.UserId });
            e.Property(x => x.Choice).HasConversion<string>();
            e.HasIndex(x => x.UserId);                    // a voter's record and "not voted yet"
            e.HasIndex(x => new { x.CaseId, x.CreatedAt }); // trending and the owner's hour-by-hour chart
        });
        b.Entity<Report>().HasKey(x => new { x.CaseId, x.UserId });

        b.Entity<Notification>(e =>
        {
            e.HasIndex(x => new { x.UserId, x.CreatedAt });
            e.Property(x => x.Type).HasConversion<string>();
        });
        b.Entity<NotificationSettings>().HasKey(x => x.UserId);
        b.Entity<Subscription>(e =>
        {
            e.HasKey(x => x.UserId);
            e.HasIndex(x => x.StripeCustomerId).IsUnique(); // webhooks find the user by Stripe customer
        });
        b.Entity<User>().Property(x => x.Plan).HasConversion<string>();
    }
}
