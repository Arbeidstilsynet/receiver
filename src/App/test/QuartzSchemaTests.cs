using Arbeidstilsynet.MeldingerReceiver.App.Extensions;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;

namespace Arbeidstilsynet.MeldingerReceiver.App.Test;

public class QuartzSchemaTests(PostgresDbDemoFixture postgres)
    : IClassFixture<PostgresDbDemoFixture>
{
    [Fact]
    public async Task Quartz_ValidatesSchemaAfterReceiverMigratesEmptyDatabase()
    {
        var connectionString = postgres.ConnectionString;
        var options = new DbContextOptionsBuilder<ReceiverDbContext>()
            .UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("ef_migrations_history")
            )
            .Options;
        await using var db = new ReceiverDbContext(options);
        await new DatabaseMigrationService(
            db,
            NullLogger<DatabaseMigrationService>.Instance
        ).RunMigrations();

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddQuartz(connectionString)
            .BuildServiceProvider();

        // Initializing the persistent store validates its schema without running jobs.
        var scheduler = await services
            .GetRequiredService<ISchedulerFactory>()
            .GetScheduler(TestContext.Current.CancellationToken);
        await scheduler.Shutdown(cancellationToken: TestContext.Current.CancellationToken);
    }
}
