using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.Db;

public class Migration_AddQuartzFiredTriggerOccurrence_Tests : IAsyncLifetime
{
    private readonly PostgresDbDemoFixture _fixture = new();

    public ValueTask InitializeAsync() => _fixture.InitializeAsync();

    public ValueTask DisposeAsync() => _fixture.DisposeAsync();

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Migration_AddsOccurrenceColumnsAndPreservesExistingRows(
        bool upgradeFrom1170,
        bool manuallyPatched
    )
    {
        var ct = TestContext.Current.CancellationToken;
        var options = new DbContextOptionsBuilder<ReceiverDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options;
        await using var db = new ReceiverDbContext(options);
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync(ct);

        if (upgradeFrom1170)
        {
            await db.Database.MigrateAsync("20261126072244_UpdatePendingModelChanges", ct);
            await using var insert = new NpgsqlCommand(
                """
                INSERT INTO quartz.qrtz_fired_triggers
                    (sched_name, entry_id, trigger_name, trigger_group, instance_name,
                     fired_time, sched_time, priority, state, is_nonconcurrent)
                VALUES ('scheduler', 'entry', 'trigger', 'group', 'instance',
                        123, 120, 5, 'EXECUTING', false);
                """,
                connection
            );
            await insert.ExecuteNonQueryAsync(ct);
        }

        if (manuallyPatched)
        {
            await using var patch = new NpgsqlCommand(
                """
                ALTER TABLE quartz.qrtz_fired_triggers
                    ADD COLUMN occurrence_time bigint,
                    ADD COLUMN retry_attempt integer;
                UPDATE quartz.qrtz_fired_triggers SET occurrence_time = 110, retry_attempt = 2;
                """,
                connection
            );
            await patch.ExecuteNonQueryAsync(ct);
        }

        await db.Database.MigrateAsync(ct);

        await using var select = new NpgsqlCommand(
            "SELECT entry_id, sched_time, occurrence_time, retry_attempt FROM quartz.qrtz_fired_triggers",
            connection
        );
        await using var reader = await select.ExecuteReaderAsync(ct);
        reader.GetFieldType(2).ShouldBe(typeof(long));
        reader.GetFieldType(3).ShouldBe(typeof(int));
        if (upgradeFrom1170)
        {
            (await reader.ReadAsync(ct)).ShouldBeTrue();
            reader.GetString(0).ShouldBe("entry");
            reader.GetInt64(1).ShouldBe(120L);
            reader.GetFieldValue<long?>(2).ShouldBe(manuallyPatched ? 110L : null);
            reader.GetFieldValue<int?>(3).ShouldBe(manuallyPatched ? 2 : null);
        }

        (await reader.ReadAsync(ct)).ShouldBeFalse();
    }
}
