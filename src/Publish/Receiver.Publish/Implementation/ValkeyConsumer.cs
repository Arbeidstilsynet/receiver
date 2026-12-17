using System.Text.Json;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.Logging;
using Valkey.Glide;

namespace Arbeidstilsynet.Receiver.Implementation;

internal class ValkeyConsumer : IValkeyConsumer
{
    private readonly ILogger<ValkeyConsumer> _logger;
    private const string DefaultConsumerName = "consumer_1";
    private const string StreamName = IConstants.Stream.StreamName;
    private const int ReclaimPageSize = 10;
    private const int PageSize = 1000;
    private readonly ValkeyConnection _valkeyConnection;

    public ValkeyConsumer(ValkeyConnection valkeyConnection, ILogger<ValkeyConsumer> logger)
    {
        _logger = logger;
        _valkeyConnection = valkeyConnection;
    }

    public async Task<Dictionary<MessageId, Melding>> ReadNewAsync(
        ConsumerManifest consumerManifest
    )
    {
        var groupName = GetGroupName(consumerManifest);
        var db = await _valkeyConnection.GetDatabaseAsync();

        await db.EnsureConsumerGroupExists(StreamName, groupName);

        var results = await ValkeyCommandTracing.Trace("XREADGROUP", StreamName, () =>
            db.StreamReadGroupAsync(
                key: StreamName,
                groupName: groupName,
                consumerName: DefaultConsumerName,
                position: StreamPosition.UndeliveredMessages,
                count: 10
            )
        );

        return await FilterAndAcknowledgeUnusable(db, consumerManifest, results);
    }

    public async Task<RetryBatch> ClaimRetriesAsync(
        ConsumerManifest consumerManifest,
        TimeSpan minIdle,
        MessageId cursor
    )
    {
        var groupName = GetGroupName(consumerManifest);
        var db = await _valkeyConnection.GetDatabaseAsync();

        var result = await ValkeyCommandTracing.Trace("XAUTOCLAIM", StreamName, () =>
            db.StreamAutoClaimAsync(
                StreamName,
                groupName,
                DefaultConsumerName,
                (long)minIdle.TotalMilliseconds,
                cursor,
                ReclaimPageSize
            )
        );

        if (result.DeletedIds is { Length: > 0 } deletedIds)
        {
            _logger.LogWarning(
                "Dropped {Count} pending messages for consumer {ConsumerName}, since they no longer exist in the stream: [{MessageIds}]",
                deletedIds.Length,
                groupName,
                string.Join(", ", deletedIds)
            );
        }

        var messages = await FilterAndAcknowledgeUnusable(
            db,
            consumerManifest,
            result.ClaimedEntries ?? []
        );
        var deliveryCounts =
            messages.Count > 0
                ? await GetDeliveryCounts(db, groupName, messages.Keys)
                : new Dictionary<MessageId, long>();

        return new()
        {
            Messages = messages,
            DeliveryCounts = deliveryCounts,
            NextCursor = result.NextStartId.IsNull
                ? StreamIds.Start
                : result.NextStartId.ToString(),
        };
    }

    public async Task MoveToDeadLetterQueueAsync(
        ConsumerManifest consumerManifest,
        IReadOnlyCollection<DeadLetter> deadLetters
    )
    {
        var groupName = GetGroupName(consumerManifest);
        var db = await _valkeyConnection.GetDatabaseAsync();
        await MoveToDeadLetterQueue(db, groupName, deadLetters);
    }

    public async Task<int> MigrateLegacyPendingAsync(
        ConsumerManifest consumerManifest,
        TimeSpan minIdle
    )
    {
        var groupName = GetGroupName(consumerManifest);
        var db = await _valkeyConnection.GetDatabaseAsync();
        await db.EnsureConsumerGroupExists(StreamName, groupName);

        var migratedKey = IConstants.Stream.DeadLetterQueueMigratedKey(groupName);
        var isFirstMigration = await ValkeyCommandTracing.Trace("SET", migratedKey, () =>
            db.StringSetAsync(migratedKey, DateTime.UtcNow.ToString("O"), null, When.NotExists)
        );
        if (!isFirstMigration)
        {
            return 0;
        }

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
            // Recently delivered entries may still be in progress; they are left to the retry flow.
            var idle = page.Where(p => p.IdleTimeInMilliseconds >= minIdle.TotalMilliseconds)
                .ToList();
            if (idle.Count > 0)
            {
                moved += await MoveLegacyPendingToDeadLetterQueue(
                    db,
                    consumerManifest,
                    idle,
                    minIdle
                );
            }
            if (page.Length < PageSize)
            {
                break;
            }
            minId = StreamIds.Next(page[^1].MessageId.ToString());
        }

        _logger.LogInformation(
            "Moved {Count} pending meldinger to the dead-letter queue of consumer {ConsumerName}",
            moved,
            groupName
        );
        return moved;
    }

    public async Task<Dictionary<MessageId, Melding>> GetDeadLettersAsync(
        ConsumerManifest consumerManifest
    )
    {
        var deadLetterQueue = IConstants.Stream.DeadLetterQueueName(GetGroupName(consumerManifest));
        var db = await _valkeyConnection.GetDatabaseAsync();
        var deadLetters = new Dictionary<MessageId, Melding>();
        ValkeyValue minId = "-";
        while (true)
        {
            var page = await ValkeyCommandTracing.Trace("XRANGE", deadLetterQueue, () =>
                db.StreamRangeAsync(deadLetterQueue, minId, null, PageSize)
            );
            foreach (var entry in page)
            {
                if (entry.GetMelding(_logger) is { } melding)
                {
                    deadLetters[entry.Id.ToString()] = melding;
                }
            }
            if (page.Length < PageSize)
            {
                return deadLetters;
            }
            minId = StreamIds.Next(page[^1].Id.ToString());
        }
    }

    public async Task<long> CountDeadLettersAsync(ConsumerManifest consumerManifest)
    {
        var deadLetterQueue = IConstants.Stream.DeadLetterQueueName(GetGroupName(consumerManifest));
        var db = await _valkeyConnection.GetDatabaseAsync();
        // Not traced: this runs on every metrics collection without a parent trace.
        return await db.StreamLengthAsync(deadLetterQueue);
    }

    public async Task<long> DeleteDeadLettersAsync(
        ConsumerManifest consumerManifest,
        IEnumerable<MessageId> deadLetterIds
    )
    {
        var deadLetterQueue = IConstants.Stream.DeadLetterQueueName(GetGroupName(consumerManifest));
        var ids = deadLetterIds.Distinct().Select(id => (ValkeyValue)id).ToArray();
        if (ids.Length == 0)
        {
            return 0;
        }
        var db = await _valkeyConnection.GetDatabaseAsync();
        return await ValkeyCommandTracing.Trace("XDEL", deadLetterQueue, () =>
            db.StreamDeleteAsync(deadLetterQueue, ids)
        );
    }

    public async Task<long> AcknowledgeMessageAsync(
        ConsumerManifest consumerManifest,
        MessageId messageId
    )
    {
        var groupName = GetGroupName(consumerManifest);
        var db = await _valkeyConnection.GetDatabaseAsync();
        return await ValkeyCommandTracing.Trace("XACK", StreamName, () =>
            db.StreamAcknowledgeAsync(StreamName, groupName, messageId)
        );
    }

    public async Task<long> AcknowledgeMessagesAsync(
        ConsumerManifest consumerManifest,
        IEnumerable<MessageId> messageIds
    )
    {
        var groupName = GetGroupName(consumerManifest);
        var db = await _valkeyConnection.GetDatabaseAsync();
        return await Acknowledge(db, groupName, messageIds);
    }

    private static async Task<long> Acknowledge(
        IDatabase db,
        string groupName,
        IEnumerable<MessageId> messageIds
    )
    {
        var ids = messageIds.Select(id => (ValkeyValue)id).ToArray();
        if (ids.Length == 0)
        {
            return 0;
        }
        return await ValkeyCommandTracing.Trace("XACK", StreamName, () =>
            db.StreamAcknowledgeAsync(StreamName, groupName, ids)
        );
    }

    /// <summary>
    /// Acknowledges entries that do not match the manifest (they are not meant for this consumer)
    /// and entries that cannot be parsed (they can never be consumed), and returns the rest.
    /// </summary>
    private async Task<Dictionary<MessageId, Melding>> FilterAndAcknowledgeUnusable(
        IDatabase db,
        ConsumerManifest consumerManifest,
        IEnumerable<StreamEntry> entries
    )
    {
        var (matchedEntries, excludedEntries) = entries.GetMeldinger(
            consumerManifest,
            out var errors,
            _logger
        );

        if (errors.Count != 0)
        {
            _logger.LogError(
                "Invalid messages consumed and acknowledged: [{Errors}]",
                string.Join(", ", errors)
            );
        }

        await Acknowledge(db, GetGroupName(consumerManifest), [.. excludedEntries, .. errors]);
        return matchedEntries;
    }

    private async Task<int> MoveLegacyPendingToDeadLetterQueue(
        IDatabase db,
        ConsumerManifest consumerManifest,
        List<StreamPendingMessageInfo> pending,
        TimeSpan minIdle
    )
    {
        var groupName = GetGroupName(consumerManifest);
        // Claiming with the same min idle time skips entries that were redelivered in the meantime.
        // Entries that no longer exist in the stream are removed from the pending list by the server.
        var claimed = await ValkeyCommandTracing.Trace("XCLAIM", StreamName, () =>
            db.StreamClaimAsync(
                StreamName,
                groupName,
                DefaultConsumerName,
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
        var matched = await FilterAndAcknowledgeUnusable(db, consumerManifest, entries);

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
        await MoveToDeadLetterQueue(db, groupName, deadLetters);
        return deadLetters.Count;
    }

    private static async Task MoveToDeadLetterQueue(
        IDatabase db,
        string groupName,
        IReadOnlyCollection<DeadLetter> deadLetters
    )
    {
        if (deadLetters.Count == 0)
        {
            return;
        }

        var deadLetterQueue = IConstants.Stream.DeadLetterQueueName(groupName);
        var failedAt = DateTime.UtcNow.ToString("O");
        var transaction = db.CreateTransaction();
        var commands = deadLetters
            .Select(d =>
                (Task)transaction.StreamAddAsync(deadLetterQueue, d.ToStreamEntry(failedAt))
            )
            .Append(
                transaction.StreamAcknowledgeAsync(
                    StreamName,
                    groupName,
                    deadLetters.Select(d => (ValkeyValue)d.OriginalId).ToArray()
                )
            )
            .ToList();

        var committed = await ValkeyCommandTracing.Trace("MULTI", deadLetterQueue, () =>
            transaction.ExecuteAsync()
        );
        if (!committed)
        {
            throw new InvalidOperationException(
                $"Could not move {deadLetters.Count} messages to {deadLetterQueue}."
            );
        }
        await Task.WhenAll(commands);
    }

    private static async Task<Dictionary<MessageId, long>> GetDeliveryCounts(
        IDatabase db,
        string groupName,
        IReadOnlyCollection<MessageId> messageIds
    )
    {
        var wanted = messageIds.ToHashSet();
        var sorted = messageIds.OrderBy(StreamIds.Parse).ToList();
        var counts = new Dictionary<MessageId, long>();
        ValkeyValue minId = sorted[0];
        ValkeyValue maxId = sorted[^1];
        while (true)
        {
            var page = await ValkeyCommandTracing.Trace("XPENDING", StreamName, () =>
                db.StreamPendingMessagesAsync(
                    StreamName,
                    groupName,
                    PageSize,
                    ValkeyValue.Null,
                    minId,
                    maxId
                )
            );
            foreach (var info in page)
            {
                var id = info.MessageId.ToString();
                if (wanted.Contains(id))
                {
                    counts[id] = info.DeliveryCount;
                }
            }
            if (page.Length < PageSize || counts.Count == wanted.Count)
            {
                return counts;
            }
            minId = StreamIds.Next(page[^1].MessageId.ToString());
        }
    }

    private static string GetGroupName(ConsumerManifest consumerManifest)
    {
        if (string.IsNullOrWhiteSpace(consumerManifest.ConsumerName))
        {
            throw new ArgumentException(
                "ConsumerManifest.ConsumerName must be set.",
                nameof(consumerManifest)
            );
        }

        return consumerManifest.ConsumerName;
    }
}

/// <summary>
/// Extensions for ValkeyConsumer
/// </summary>
file static class ValkeyConsumerExtensions
{
    /// <summary>
    /// Extracts and filters <see cref="Melding"/> objects from Redis stream entries.
    /// </summary>
    /// <param name="entries">The Redis stream entries to process.</param>
    /// <param name="consumerManifest">The consumer manifest used as a message filter.</param>
    /// <param name="errors">Outputs a list of message IDs that failed to deserialize or did not pass the filter.</param>
    /// <param name="logger">Optional logger used to report deserialization errors.</param>
    /// <returns>Pair of a dictionary of successfully filtered <see cref="Melding"/> objects keyed by their message ID and a list of excluded objects.</returns>
    public static (
        Dictionary<MessageId, Melding> MatchedEntries,
        List<MessageId> ExcludedEntries
    ) GetMeldinger(
        this IEnumerable<StreamEntry> entries,
        ConsumerManifest consumerManifest,
        out List<MessageId> errors,
        ILogger<ValkeyConsumer>? logger = null
    )
    {
        errors = [];
        List<MessageId> excludedMessages = [];

        var matches = new Dictionary<MessageId, Melding>();

        bool matchesConsumerManifest(Melding dto) =>
            consumerManifest.AppRegistrations is { Count: > 0 }
            && consumerManifest.AppRegistrations.Any(r => MatchesRegistration(r, dto));

        static bool MatchesRegistration(AppRegistration registration, Melding dto)
        {
            if (dto.Source != registration.MessageSource)
            {
                return false;
            }

            if (
                string.IsNullOrWhiteSpace(registration.AppId)
                || string.IsNullOrWhiteSpace(dto.ApplicationId)
            )
            {
                return false;
            }

            return string.Equals(
                dto.ApplicationId,
                registration.AppId,
                StringComparison.OrdinalIgnoreCase
            );
        }
        foreach (var entry in entries.ToDictionary(e => e.Id.ToString(), e => e.GetMelding(logger)))
        {
            if (entry.Value is null)
            {
                errors.Add(entry.Key);
            }
            else if (matchesConsumerManifest(entry.Value))
            {
                matches.Add(entry.Key, entry.Value);
            }
            else
            {
                excludedMessages.Add(entry.Key);
            }
        }

        return (matches, excludedMessages);
    }

    /// <summary>
    /// Attempts to deserialize a <see cref="Melding"/> object from a Redis stream entry.
    /// </summary>
    /// <param name="entry">The Redis stream entry containing the message data.</param>
    /// <param name="logger">Optional logger used to report deserialization errors.</param>
    /// <returns>The deserialized <see cref="Melding"/> object, or null if deserialization fails.</returns>
    public static Melding? GetMelding(
        this StreamEntry entry,
        ILogger<ValkeyConsumer>? logger = null
    )
    {
        if (entry.GetPayload() is not { } meldingJson)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Melding>(meldingJson);
        }
        catch (Exception e)
        {
            logger?.LogError(
                e,
                "Could not process valkey message with id {ValkeyMessageId} and value {ValkeyValue}",
                entry.Id,
                meldingJson
            );
            return null;
        }
    }

    /// <summary>
    /// Returns the serialized melding of a stream entry, or null if it has none.
    /// </summary>
    public static string? GetPayload(this StreamEntry entry)
    {
        var nameValueEntry = entry.Values?.FirstOrDefault(v =>
            v.Name == IConstants.Stream.MessageKey
        );
        return nameValueEntry is { } value && value.Value.ToString() is { Length: > 0 } payload
            ? payload
            : null;
    }

    public static NameValueEntry[] ToStreamEntry(this DeadLetter deadLetter, string failedAt) =>
        [
            new(IConstants.Stream.MessageKey, deadLetter.Payload),
            new(DeadLetterFields.OriginalId, deadLetter.OriginalId),
            new(DeadLetterFields.Attempts, deadLetter.Attempts),
            new(DeadLetterFields.Reason, deadLetter.Reason),
            new(DeadLetterFields.FailedAt, failedAt),
            new(DeadLetterFields.Error, deadLetter.Error ?? ""),
            new(DeadLetterFields.TraceId, deadLetter.TraceId ?? ""),
            new(DeadLetterFields.OriginalTraceId, deadLetter.OriginalTraceId ?? ""),
        ];
}
