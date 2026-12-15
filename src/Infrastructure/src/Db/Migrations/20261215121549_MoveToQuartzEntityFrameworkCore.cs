using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Quartz;

#nullable disable

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db.Migrations
{
    /// <summary>
    /// Moves the Quartz tables from AppAny.Quartz.EntityFrameworkCore.Migrations to
    /// Quartz.EntityFrameworkCore and brings them to the Quartz 4.10 schema.
    /// </summary>
    public partial class MoveToQuartzEntityFrameworkCore : Migration
    {
        private static readonly string[] FiredTriggerColumns = ["occurrence_time", "retry_attempt"];

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Brings the AppAny schema to Quartz 4.9: stops the trigger -> job FK cascading, adds
            // qrtz_trigger_status, the missing history indexes and the 4.9 columns.
            migrationBuilder.MoveQuartzTablesFromAppAny(tables => tables.Schema = "quartz");

            // Databases patched by hand for #373 already have these columns, so add them only where missing.
            migrationBuilder.Operations.RemoveAll(op =>
                op is AddColumnOperation { Schema: "quartz", Table: "qrtz_fired_triggers" } add
                && FiredTriggerColumns.Contains(add.Name)
            );
            migrationBuilder.Sql(
                """
                ALTER TABLE quartz.qrtz_fired_triggers ADD COLUMN IF NOT EXISTS occurrence_time bigint;
                ALTER TABLE quartz.qrtz_fired_triggers ADD COLUMN IF NOT EXISTS retry_attempt integer;
                """
            );

            // Added by Quartz 4.10, after what the move brings.
            migrationBuilder.AddColumn<string>(
                name: "requested_by",
                schema: "quartz",
                table: "qrtz_execution_history",
                type: "varchar(200)",
                nullable: true
            );

            migrationBuilder.AddColumn<string>(
                name: "items",
                schema: "quartz",
                table: "qrtz_execution_history",
                type: "text",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "item_count",
                schema: "quartz",
                table: "qrtz_execution_history",
                type: "integer",
                nullable: true
            );

            migrationBuilder.AddColumn<int>(
                name: "failed_item_count",
                schema: "quartz",
                table: "qrtz_execution_history",
                type: "integer",
                nullable: true
            );
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // One-way: the columns may hold recovery data, and the old FK/indexes are not worth restoring.
        }
    }
}
