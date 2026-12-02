using BookingEngine.Api.Common.Domain;
using BookingEngine.Api.Common.Tenancy;
using Microsoft.EntityFrameworkCore;

namespace BookingEngine.Api.Common.Persistence;

public sealed class AppDbContext(
    DbContextOptions<AppDbContext> options,
    ITenantContext tenantContext) : DbContext(options)
{
    // Evaluated dynamically per query by EF Core (never cached across requests)
    private Guid? CurrentTenantId => tenantContext.TenantId;

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<Resource> Resources => Set<Resource>();
    public DbSet<AvailabilitySchedule> AvailabilitySchedules => Set<AvailabilitySchedule>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<TenantMembership> TenantMemberships => Set<TenantMembership>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Tenant Configuration
        modelBuilder.Entity<Tenant>(builder =>
        {
            builder.HasKey(t => t.Id);
            builder.Property(t => t.Name).HasMaxLength(120).IsRequired();
            builder.Property(t => t.Slug).HasMaxLength(60).IsRequired();
            builder.HasIndex(t => t.Slug).IsUnique();
            builder.Property(t => t.IanaTimezone).HasMaxLength(64).IsRequired();
        });

        // Resource Configuration
        modelBuilder.Entity<Resource>(builder =>
        {
            builder.HasKey(r => r.Id);
            builder.Property(r => r.Name).HasMaxLength(120).IsRequired();
            builder.Property(r => r.ResourceType).HasConversion<string>().HasMaxLength(32);
            builder.Property<uint>("xmin").IsRowVersion(); // Optimistic concurrency
            builder.HasIndex(r => r.TenantId);

            builder.HasQueryFilter(r => r.TenantId == CurrentTenantId);
        });

        // AvailabilitySchedule Configuration
        modelBuilder.Entity<AvailabilitySchedule>(builder =>
        {
            builder.HasKey(s => s.Id);
            builder.HasIndex(s => new { s.TenantId, s.ResourceId, s.DayOfWeek });

            builder.HasQueryFilter(s => s.TenantId == CurrentTenantId);
        });

        // Booking Configuration
        modelBuilder.Entity<Booking>(builder =>
        {
            builder.HasKey(b => b.Id);
            builder.Property(b => b.CustomerEmail).HasMaxLength(255).IsRequired();
            builder.Property(b => b.IdempotencyKey).HasMaxLength(128).IsRequired();
            builder.Property(b => b.Status).HasConversion<string>().HasMaxLength(24);
            builder.Property<uint>("xmin").IsRowVersion(); // Optimistic concurrency

            // Prevent duplicate submissions per tenant for the same Idempotency-Key
            builder.HasIndex(b => new { b.TenantId, b.IdempotencyKey }).IsUnique();
            
            // Prevent overlapping bookings for the same resource
            builder.HasIndex(b => new { b.TenantId, b.ResourceId, b.StartUtc, b.EndUtc });

            builder.HasQueryFilter(b => b.TenantId == CurrentTenantId);
        });

        // OutboxMessage Configuration
        modelBuilder.Entity<OutboxMessage>(builder =>
        {
            builder.ToTable("outbox_messages");
            builder.HasKey(o => o.Id);
            builder.Property(o => o.Id).HasColumnName("id");
            builder.Property(o => o.TenantId).HasColumnName("tenant_id");
            builder.Property(o => o.EventType).HasMaxLength(128).IsRequired().HasColumnName("event_type");
            builder.Property(o => o.Payload).HasColumnType("jsonb").IsRequired().HasColumnName("payload");
            builder.Property(o => o.OccurredAtUtc).HasColumnName("occurred_at_utc");
            builder.Property(o => o.ProcessedAtUtc).HasColumnName("processed_at_utc");
            builder.Property(o => o.Error).HasColumnName("error");

            builder.Property(o => o.AttemptCount)
                .HasColumnName("attempt_count")
                .HasDefaultValue(0)
                .IsRequired();

            builder.Property(o => o.LastAttemptAtUtc)
                .HasColumnName("last_attempt_at_utc");

            builder.Property(o => o.NextAttemptAtUtc)
                .HasColumnName("next_attempt_at_utc");

            builder.Property(o => o.LastError)
                .HasColumnName("last_error")
                .HasMaxLength(2000);

            builder.Property(o => o.DeadLetteredAtUtc)
                .HasColumnName("dead_lettered_at_utc");

            // Filtered index keeps background worker polling fast with backoff scheduling
            builder.HasIndex(o => new { o.ProcessedAtUtc, o.DeadLetteredAtUtc, o.NextAttemptAtUtc, o.OccurredAtUtc })
                .HasDatabaseName("ix_outbox_messages_pending_backoff")
                .HasFilter("processed_at_utc IS NULL AND dead_lettered_at_utc IS NULL");
        });

        // TenantMembership Configuration
        modelBuilder.Entity<TenantMembership>(entity =>
        {
            entity.ToTable("tenant_memberships");

            entity.HasKey(m => m.Id);

            entity.Property(m => m.Id).HasColumnName("id");
            entity.Property(m => m.UserId).HasColumnName("user_id").IsRequired();
            entity.Property(m => m.TenantId).HasColumnName("tenant_id").IsRequired();
            entity.Property(m => m.Role).HasColumnName("role").HasMaxLength(64).IsRequired();
            entity.Property(m => m.IsActive).HasColumnName("is_active").IsRequired();
            entity.Property(m => m.CreatedAtUtc).HasColumnName("created_at_utc").IsRequired();

            // Prevents duplicate membership rows and speeds up (user_id, tenant_id) lookups
            entity.HasIndex(m => new { m.UserId, m.TenantId })
                .IsUnique()
                .HasDatabaseName("ix_tenant_memberships_user_id_tenant_id");

            // Filtered index for fast lookups of active memberships
            entity.HasIndex(m => new { m.UserId, m.TenantId, m.IsActive })
                .HasFilter("\"is_active\" = true")
                .HasDatabaseName("ix_tenant_memberships_user_tenant_active");
        });
    }
}
