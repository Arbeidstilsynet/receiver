using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db.Migrations;

/// <summary>
/// Makes consumer names unique. Concurrent registrations could create duplicate rows for one consumer. Each of them
/// may track its own Altinn subscription, so the migration doesn't pick one: it fails while duplicates exist, and
/// they have to be reconciled manually (unsubscribe the obsolete Altinn subscriptions, delete the obsolete rows).
/// </summary>
public partial class UniqueConsumerName : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            DO $$
            DECLARE duplicates text;
            BEGIN
                SELECT string_agg(quote_literal("ConsumerName"), ', ')
                INTO duplicates
                FROM (
                    SELECT "ConsumerName"
                    FROM public.registered_subscriptions
                    GROUP BY "ConsumerName"
                    HAVING count(*) > 1
                ) duplicated;
                IF duplicates IS NOT NULL THEN
                    RAISE EXCEPTION 'registered_subscriptions contains several rows for the consumers %. Unsubscribe the obsolete Altinn subscriptions and delete the obsolete rows before migrating.', duplicates;
                END IF;
            END $$;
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
