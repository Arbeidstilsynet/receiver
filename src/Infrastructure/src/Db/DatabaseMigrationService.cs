using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;

internal class DatabaseMigrationService(
    ReceiverDbContext dbContext,
    IDistributedLock distributedLock,
    ILogger<DatabaseMigrationService> logger
) : IDatabaseMigrationService
{
    public async Task RunMigrations()
    {
        // Every replica migrates on startup; EF Core's migration lock doesn't prevent concurrent runs on Postgres.
        await using var migrationsLock = await distributedLock.Acquire(
            DistributedLockNames.Migrations,
            TimeSpan.FromMinutes(30)
        );
        logger.LogInformation("Applying database migrations...");
        await dbContext.Database.MigrateAsync();
        logger.LogInformation("Database migrations applied successfully");
    }
}
