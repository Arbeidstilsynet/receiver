using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;

internal class DatabaseMigrationService(
    ReceiverDbContext dbContext,
    IDistributedLock distributedLock,
    ILogger<DatabaseMigrationService> logger
) : IDatabaseMigrationService
{
    public async Task RunMigrations()
    {
        // The lock connects to the database, so it has to exist before the lock is taken.
        await EnsureDatabaseExists();
        // Every replica migrates on startup; EF Core's migration lock doesn't prevent concurrent runs on Postgres.
        await using var migrationsLock = await distributedLock.Acquire(
            DistributedLockNames.Migrations,
            TimeSpan.FromMinutes(30)
        );
        logger.LogInformation("Applying database migrations...");
        await dbContext.Database.MigrateAsync();
        logger.LogInformation("Database migrations applied successfully");
    }

    private async Task EnsureDatabaseExists()
    {
        var databaseCreator = dbContext.GetService<IRelationalDatabaseCreator>();
        if (await databaseCreator.ExistsAsync())
        {
            return;
        }
        try
        {
            await databaseCreator.CreateAsync();
            logger.LogInformation("Created the database");
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.DuplicateDatabase)
        {
            // Another replica created it meanwhile.
        }
    }
}
