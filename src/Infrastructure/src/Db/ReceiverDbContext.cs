using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db.Model;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;

internal class ReceiverDbContext(DbContextOptions<ReceiverDbContext> dbContextOption)
    : DbContext(dbContextOption)
{
    public DbSet<MeldingEntity> Meldinger { get; set; }
    public DbSet<DocumentEntity> Documents { get; set; }

    public DbSet<SubscriptionEntity> Subscriptions { get; set; }
    public DbSet<AltinnSubscriptionEntity> AltinnApps { get; set; }

    public DbSet<ApiSubscriptionEntity> ApiApps { get; set; }

    public override int SaveChanges()
    {
        AddTimestamps();
        return base.SaveChanges();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<MeldingEntity>(builder =>
        {
            builder
                .Property(m => m.ShortId)
                .HasComputedColumnSql("right(\"Id\"::text, 12)", stored: true);
            builder.HasIndex(m => m.ShortId);
        });

        // Soft-deleted documents are hidden from every query unless IgnoreQueryFilters() is used.
        modelBuilder.Entity<DocumentEntity>().HasQueryFilter(d => d.DeletedAt == null);

        // Must match the store's TablePrefix ("quartz.qrtz_") in App's AddQuartz.
        modelBuilder.AddQuartzTables(Database.ProviderName, tables =>
        {
            tables.Schema = "quartz";
            tables.TablePrefix = "QRTZ_";
        });
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        AddTimestamps();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        AddTimestamps();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void AddTimestamps()
    {
        var entities = ChangeTracker
            .Entries()
            .Where(x =>
                x.Entity is BaseEntity
                && (x.State == EntityState.Added || x.State == EntityState.Modified)
            );

        foreach (var entity in entities)
        {
            var now = DateTime.UtcNow; // current datetime

            if (
                entity.State == EntityState.Added
                && ((BaseEntity)entity.Entity).CreatedAt == default
            )
            {
                ((BaseEntity)entity.Entity).CreatedAt = now;
            }
            ((BaseEntity)entity.Entity).UpdatedAt = now;
        }
    }
}
