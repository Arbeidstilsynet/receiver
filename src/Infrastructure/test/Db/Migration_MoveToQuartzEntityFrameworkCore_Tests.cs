using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.Db
{
    public class Migration_MoveToQuartzEntityFrameworkCore_Tests(PostgresDbDemoFixture fixture)
        : IClassFixture<PostgresDbDemoFixture>,
            IAsyncLifetime
    {
        private const string LastAppAnyMigration = "20261126072244_UpdatePendingModelChanges";

        public ValueTask InitializeAsync() => fixture.InitializeAsync();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Migration_KeepsQuartzDataAndAddsQuartz410Schema(bool patchedByHand)
        {
            var ct = TestContext.Current.CancellationToken;
            var connStr = await CreateDatabase(
                $"quartz_move_{patchedByHand}".ToLowerInvariant(),
                ct
            );
            var options = new DbContextOptionsBuilder<ReceiverDbContext>()
                .UseNpgsql(connStr)
                .Options;

            await using (var db = new ReceiverDbContext(options))
            {
                await db.Database.MigrateAsync(LastAppAnyMigration, cancellationToken: ct);
            }

            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync(ct);

            if (patchedByHand)
            {
                // The manual workaround for #373.
                await Execute(
                    conn,
                    """
                    ALTER TABLE quartz.qrtz_fired_triggers ADD COLUMN occurrence_time bigint;
                    ALTER TABLE quartz.qrtz_fired_triggers ADD COLUMN retry_attempt integer;
                    """,
                    ct
                );
            }

            await Execute(
                conn,
                """
                INSERT INTO quartz.qrtz_job_details
                    (sched_name, job_name, job_group, job_class_name, is_durable, is_nonconcurrent, is_update_data, requests_recovery)
                VALUES ('sched', 'RecoveryJob', 'DEFAULT', 'RecoveryJob', true, false, false, false);
                INSERT INTO quartz.qrtz_triggers
                    (sched_name, trigger_name, trigger_group, job_name, job_group, next_fire_time, priority, trigger_state, trigger_type, start_time)
                VALUES ('sched', 'RecoveryJob-trigger', 'DEFAULT', 'RecoveryJob', 'DEFAULT', 1000, 5, 'WAITING', 'SIMPLE', 1);
                INSERT INTO quartz.qrtz_simple_triggers
                    (sched_name, trigger_name, trigger_group, repeat_count, repeat_interval, times_triggered)
                VALUES ('sched', 'RecoveryJob-trigger', 'DEFAULT', -1, 3600000, 7);
                INSERT INTO quartz.qrtz_fired_triggers
                    (sched_name, entry_id, trigger_name, trigger_group, instance_name, fired_time, sched_time, priority, state, job_name, job_group, is_nonconcurrent, requests_recovery)
                VALUES ('sched', 'entry-1', 'RecoveryJob-trigger', 'DEFAULT', 'pod-1', 900, 900, 5, 'EXECUTING', 'RecoveryJob', 'DEFAULT', false, false);
                """,
                ct
            );
            if (patchedByHand)
            {
                await Execute(
                    conn,
                    "UPDATE quartz.qrtz_fired_triggers SET occurrence_time = 42, retry_attempt = 1;",
                    ct
                );
            }

            await using (var db = new ReceiverDbContext(options))
            {
                await db.Database.MigrateAsync(cancellationToken: ct);
                (await db.Database.GetPendingMigrationsAsync(ct)).ShouldBeEmpty();
            }

            (
                await Scalar<long>(
                    conn,
                    "SELECT times_triggered FROM quartz.qrtz_simple_triggers WHERE trigger_name = 'RecoveryJob-trigger'",
                    ct
                )
            ).ShouldBe(7);
            (
                await Scalar<string>(
                    conn,
                    "SELECT trigger_state FROM quartz.qrtz_triggers WHERE trigger_name = 'RecoveryJob-trigger'",
                    ct
                )
            ).ShouldBe("WAITING");
            (
                await Scalar<object>(
                    conn,
                    "SELECT occurrence_time FROM quartz.qrtz_fired_triggers WHERE entry_id = 'entry-1'",
                    ct
                )
            ).ShouldBe(patchedByHand ? 42L : DBNull.Value);

            (
                await Scalar<long>(
                    conn,
                    """
                    SELECT count(*) FROM information_schema.columns
                    WHERE table_schema = 'quartz' AND table_name = 'qrtz_execution_history'
                      AND column_name IN ('requested_by', 'items', 'item_count', 'failed_item_count')
                    """,
                    ct
                )
            ).ShouldBe(4);
            (
                await Scalar<bool>(
                    conn,
                    "SELECT to_regclass('quartz.qrtz_trigger_status') IS NOT NULL",
                    ct
                )
            ).ShouldBeTrue();
        }

        private async Task<string> CreateDatabase(string name, CancellationToken ct)
        {
            await using (var conn = new NpgsqlConnection(fixture.ConnectionString))
            {
                await conn.OpenAsync(ct);
                await Execute(conn, $"CREATE DATABASE {name}", ct);
            }
            return new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
            {
                Database = name,
            }.ConnectionString;
        }

        private static async Task Execute(NpgsqlConnection conn, string sql, CancellationToken ct)
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        private static async Task<T> Scalar<T>(
            NpgsqlConnection conn,
            string sql,
            CancellationToken ct
        )
        {
            await using var cmd = new NpgsqlCommand(sql, conn);
            return (T)(await cmd.ExecuteScalarAsync(ct))!;
        }
    }
}
