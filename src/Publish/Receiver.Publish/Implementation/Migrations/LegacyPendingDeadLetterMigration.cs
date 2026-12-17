using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.Logging;
using Valkey.Glide;

namespace Arbeidstilsynet.Receiver.Implementation.Migrations;

/// <summary>
/// Upgrade from 1.x, where the consumer group's pending entries list acted as the dead-letter queue: moves pending
/// meldinger that have been idle for at least <see cref="RetryPolicy.RetryAfter"/> to the dead-letter queue (reason
/// <see cref="DeadLetterReason.Migrated"/>) without consuming them. Recently delivered entries are left to the
/// retry flow.
/// <para>
/// Runs once per consumer, tracked by <see cref="IConstants.Stream.DeadLetterQueueMigratedKey"/>. The key is only
/// set after a successful run, so a failed run is repeated on the next start. Can be removed once all consumers
/// run 2.x or later.
/// </para>
/// </summary>
internal class LegacyPendingDeadLetterMigration(
    ValkeyConnection valkeyConnection,
    IValkeyConsumer valkeyConsumer,
    ILogger<LegacyPendingDeadLetterMigration> logger
) : IConsumerStartupMigration
{
    private const string StreamName = IConstants.Stream.StreamName;
    private const int PageSize = 1000;

    public async Task RunAsync(ConsumerManifest consumerManifest, RetryPolicy retryPolicy)
    {
        using var activity = ReceiverTracer.Source.StartActivity();
        var groupName = ValkeyConsumer.GetGroupName(consumerManifest);
        var db = await valkeyConnection.GetDatabaseAsync();

        var migratedKey = IConstants.Stream.DeadLetterQueueMigratedKey(groupName);
        if (
            await ValkeyCommandTracing.Trace("EXISTS", migratedKey, () =>
                db.KeyExistsAsync(migratedKey)
            )
        )
        {
            return;
        }

        await db.EnsureConsumerGroupExists(StreamName, groupName);
        var minIdle = retryPolicy.RetryAfter;
        var moved = 0;
        ValkeyValue minId = "-";
        while (true)
        {
            var page = await ValkeyCommandTracing.Trace("XPENDING", StreamName, () =>
                db.StreamPendingMessagesAsync(
                    StreamName,
                    groupName,
                    PageSize,
                    ValkeyValue.Null,
                    minId
                )
            );
            var idle = page.Where(p => p.IdleTimeInMilliseconds >= minIdle.TotalMilliseconds)
                .ToList();
            if (idle.Count > 0)
            {
                moved += await MoveToDeadLetterQueue(db, consumerManifest, idle, minIdle);
            }
            if (page.Length < PageSize)
            {
                break;
            }
            minId = StreamIds.Next(page[^1].MessageId.ToString());
        }

        await ValkeyCommandTracing.Trace("SET", migratedKey, () =>
            db.StringSetAsync(migratedKey, DateTime.UtcNow.ToString("O"), null, When.NotExists)
        );
        logger.LogInformation(
            "Moved {Count} pending meldinger to the dead-letter queue of consumer {ConsumerName}",
            moved,
            groupName
        );
    }

    private async Task<int> MoveToDeadLetterQueue(
        IDatabase db,
        ConsumerManifest consumerManifest,
        List<StreamPendingMessageInfo> pending,
        TimeSpan minIdle
    )
    {
        // Claiming with the same min idle time skips entries that were redelivered in the meantime, including
        // ones claimed by a concurrent run on another replica.
        // Entries that no longer exist in the stream are removed from the pending list by the server.
        var claimed = await ValkeyCommandTracing.Trace("XCLAIM", StreamName, () =>
            db.StreamClaimAsync(
                StreamName,
                ValkeyConsumer.GetGroupName(consumerManifest),
                ValkeyConsumer.DefaultConsumerName,
                (long)minIdle.TotalMilliseconds,
                pending.Select(p => p.MessageId).ToArray()
            )
        );
        var entries = claimed.Where(e => !e.IsNull).ToList();
        var deliveryCounts = pending.ToDictionary(
            p => p.MessageId.ToString(),
            p => (long)p.DeliveryCount
        );
        var payloads = entries.ToDictionary(e => e.Id.ToString(), e => e.GetPayload());

        var (matched, excluded) = entries.GetMeldinger(consumerManifest, out var errors, logger);
        if (errors.Count != 0)
        {
            logger.LogError(
                "Invalid messages acknowledged during migration: [{Errors}]",
                string.Join(", ", errors)
            );
        }
        await valkeyConsumer.AcknowledgeMessagesAsync(consumerManifest, [.. excluded, .. errors]);

        var deadLetters = matched
            .Keys.Select(id => new DeadLetter
            {
                OriginalId = id,
                Payload = payloads[id]!,
                Attempts = deliveryCounts[id],
                Reason = DeadLetterReason.Migrated,
                Error =
                    "Moved from the pending entries list when upgrading to the dead-letter queue.",
            })
            .ToList();
        await valkeyConsumer.MoveToDeadLetterQueueAsync(consumerManifest, deadLetters);
        return deadLetters.Count;
    }
}
