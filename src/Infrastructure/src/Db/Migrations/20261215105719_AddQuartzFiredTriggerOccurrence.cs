using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db.Migrations;

[DbContext(typeof(ReceiverDbContext))]
[Migration("20261215105719_AddQuartzFiredTriggerOccurrence")]
public partial class AddQuartzFiredTriggerOccurrence : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // These Quartz 4.9+ columns are not mapped by AppAny and may already exist from a manual repair.
        migrationBuilder.Sql(
            """
            ALTER TABLE quartz.qrtz_fired_triggers
                ADD COLUMN IF NOT EXISTS occurrence_time bigint,
                ADD COLUMN IF NOT EXISTS retry_attempt integer;
            """
        );
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            ALTER TABLE quartz.qrtz_fired_triggers
                DROP COLUMN IF EXISTS occurrence_time,
                DROP COLUMN IF EXISTS retry_attempt;
            """
        );
    }
}
