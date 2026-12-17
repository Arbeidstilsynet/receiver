using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db.Migrations;

/// <summary>
/// Makes consumer names unique. Concurrent registrations could create duplicate rows for one consumer; the
/// newest row per consumer is kept, the registered apps of the others are removed by the cascading foreign keys.
/// </summary>
public partial class UniqueConsumerName : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DELETE FROM public.registered_subscriptions
            WHERE "Id" IN (
                SELECT "Id" FROM (
                    SELECT "Id", row_number() OVER (
                        PARTITION BY "ConsumerName"
                        ORDER BY "UpdatedAt" DESC, "CreatedAt" DESC, "Id"
                    ) AS rank
                    FROM public.registered_subscriptions
                ) ranked
                WHERE ranked.rank > 1
            );
            """
        );

        migrationBuilder.DropIndex(
            name: "IX_registered_subscriptions_ConsumerName",
            schema: "public",
            table: "registered_subscriptions"
        );

        migrationBuilder.CreateIndex(
            name: "IX_registered_subscriptions_ConsumerName",
            schema: "public",
            table: "registered_subscriptions",
            column: "ConsumerName",
            unique: true
        );
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_registered_subscriptions_ConsumerName",
            schema: "public",
            table: "registered_subscriptions"
        );

        migrationBuilder.CreateIndex(
            name: "IX_registered_subscriptions_ConsumerName",
            schema: "public",
            table: "registered_subscriptions",
            column: "ConsumerName"
        );
    }
}
