using Arbeidstilsynet.MeldingerReceiver.App.Extensions;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Quartz;

namespace Arbeidstilsynet.MeldingerReceiver.App.Test;

public class QuartzSchemaTests(PostgresDbDemoFixture postgres)
    : IClassFixture<PostgresDbDemoFixture>,
        IAsyncLifetime
{
    private const string LastAppAnyMigration = "20261126072244_UpdatePendingModelChanges";

    public ValueTask InitializeAsync() => postgres.InitializeAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Quartz_ValidatesSchemaAfterReceiverMigrations(bool upgradeFromAppAny)
    {
        var ct = TestContext.Current.CancellationToken;
        var connectionString = await CreateDatabase(
            $"quartz_schema_{upgradeFromAppAny}".ToLowerInvariant(),
            ct
        );
        var options = new DbContextOptionsBuilder<ReceiverDbContext>()
            .UseNpgsql(connectionString, npgsql =>
                npgsql.MigrationsHistoryTable("ef_migrations_history")
            )
            .Options;

        if (upgradeFromAppAny)
        {
            await using var db = new ReceiverDbContext(options);
            await db.Database.MigrateAsync(LastAppAnyMigration, cancellationToken: ct);
        }

        await using (var db = new ReceiverDbContext(options))
        {
            await new DatabaseMigrationService(
                db,
                new PostgresAdvisoryLock(db, NullLogger<PostgresAdvisoryLock>.Instance),
                NullLogger<DatabaseMigrationService>.Instance
            ).RunMigrations();
        }

        await using var services = new ServiceCollection()
            .AddLogging()
            .AddQuartz(connectionString)
            .BuildServiceProvider();

        // Initializing the persistent store validates its schema without running jobs.
        var scheduler = await services.GetRequiredService<ISchedulerFactory>().GetScheduler(ct);
        await scheduler.Shutdown(cancellationToken: ct);
    }

    private async Task<string> CreateDatabase(string name, CancellationToken ct)
    {
        await using (var conn = new NpgsqlConnection(postgres.ConnectionString))
        {
            await conn.OpenAsync(ct);
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE {name}", conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        return new NpgsqlConnectionStringBuilder(postgres.ConnectionString)
        {
            Database = name,
        }.ConnectionString;
    }
}
