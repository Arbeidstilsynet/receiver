using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Valkey.Glide;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;

internal class ValkeyConsumerGroupService : IConsumerGroupService
{
    // Owns the pending entries copied to a renamed group. Consumer replicas (Arbeidstilsynet.Receiver NuGet package)
    // read with their own names, claim these entries for a retry after RetryAfter, and remove this consumer once it
    // has been idle without pending entries for a day.
    internal const string StreamConsumerName = "consumer_1";

    private const int PageSize = 1000;

    private readonly ValkeyConnection _valkeyConnection;
    private readonly ILogger<ValkeyConsumerGroupService> _logger;
    private readonly string _streamName;

    public ValkeyConsumerGroupService(
        ValkeyConnection valkeyConnection,
        IOptions<InfrastructureConfiguration> options,
        ILogger<ValkeyConsumerGroupService> logger
    )
    {
        _valkeyConnection = valkeyConnection;
        _logger = logger;
        _streamName = options.Value.ValkeyConfiguration.StreamName
            ?? throw new InvalidOperationException("Valkey stream name is not configured.");
    }

    public async Task<ConsumerGroupInfo?> GetGroupInfo(
        string consumerName,
        CancellationToken cancellationToken = default
    ) => await GetGroupInfo(await GetDatabase(cancellationToken), consumerName);

    private async Task<ConsumerGroupInfo?> GetGroupInfo(IDatabase db, string consumerName)
    {
        if (
            !await ValkeyCommandTracing.Trace("EXISTS", _streamName, () =>
                db.KeyExistsAsync(_streamName)
            )
        )
        {
            return null;
        }

        var group = (
            await ValkeyCommandTracing.Trace("XINFO GROUPS", _streamName, () =>
                db.StreamGroupInfoAsync(_streamName)
            )
        )
            .Where(g => g.Name == consumerName)
            .Select(g => (StreamGroupInfo?)g)
            .FirstOrDefault();

        return group is { } g
            ? new ConsumerGroupInfo
            {
                Name = g.Name,
                PendingMessageCount = g.PendingMessageCount,
                LastDeliveredId = g.LastDeliveredId,
            }
            : null;
    }

    public async Task CopyGroup(
        string sourceConsumerName,
        string targetConsumerName,
        CancellationToken cancellationToken = default
    )
    {
        var db = await GetDatabase(cancellationToken);
        if (await GetGroupInfo(db, targetConsumerName) != null)
        {
            throw new InvalidOperationException(
                $"Consumer group {targetConsumerName} already exists on stream {_streamName}."
            );
        }

        var created = false;
        try
        {
            var pendingMessageCount = await CopyGroupState(
                db,
                sourceConsumerName,
                targetConsumerName,
                () => created = true,
                cancellationToken
            );
            LogCopied(sourceConsumerName, targetConsumerName, pendingMessageCount);
        }
        catch
        {
            if (created)
            {
                // Don't leave a partial copy behind; it would block retrying the rename.
                await ValkeyCommandTracing.Trace("XGROUP DESTROY", _streamName, () =>
                    db.StreamDeleteConsumerGroupAsync(_streamName, targetConsumerName)
                );
            }
            throw;
        }
    }

    private async Task<int> CopyGroupState(
        IDatabase db,
        string sourceConsumerName,
        string targetConsumerName,
        Action onCreated,
        CancellationToken cancellationToken
    )
    {
        var source = await GetGroupInfo(db, sourceConsumerName);
        if (source?.LastDeliveredId is not { } lastDeliveredId)
        {
            // Nothing to carry over; start at the end so the stream history is not replayed.
            await ValkeyCommandTracing.Trace("XGROUP CREATE", _streamName, () =>
                db.StreamCreateConsumerGroupAsync(
                    _streamName,
                    targetConsumerName,
                    StreamPosition.NewMessages,
                    createStream: true
                )
            );
            onCreated();
            return 0;
        }

        var pendingIds = await GetPendingIds(db, sourceConsumerName);
        if (pendingIds.Count == 0)
        {
            await ValkeyCommandTracing.Trace("XGROUP CREATE", _streamName, () =>
                db.StreamCreateConsumerGroupAsync(_streamName, targetConsumerName, lastDeliveredId)
            );
            onCreated();
            return 0;
        }

        // Start right before the oldest pending entry, deliver everything up to the source's
        // last delivered id to the target group, and acknowledge what the source already acknowledged.
        var oldestPending = pendingIds.Min(ParseId);
        await ValkeyCommandTracing.Trace("XGROUP CREATE", _streamName, () =>
            db.StreamCreateConsumerGroupAsync(
                _streamName,
                targetConsumerName,
                FormatId(PreviousId(oldestPending))
            )
        );
        onCreated();

        var toDeliver = await CountEntries(db, FormatId(oldestPending), lastDeliveredId);
        while (toDeliver > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entries = await ValkeyCommandTracing.Trace("XREADGROUP", _streamName, () =>
                db.StreamReadGroupAsync(
                    _streamName,
                    targetConsumerName,
                    StreamConsumerName,
                    StreamPosition.UndeliveredMessages,
                    Math.Min(toDeliver, PageSize)
                )
            );
            if (entries.Length == 0)
            {
                break;
            }
            var alreadyAcknowledged = entries
                .Select(e => e.Id)
                .Where(id => !pendingIds.Contains(id.ToString()))
                .ToArray();
            if (alreadyAcknowledged.Length > 0)
            {
                await ValkeyCommandTracing.Trace("XACK", _streamName, () =>
                    db.StreamAcknowledgeAsync(_streamName, targetConsumerName, alreadyAcknowledged)
                );
            }
            toDeliver -= entries.Length;
        }

        await ValkeyCommandTracing.Trace("XGROUP SETID", _streamName, () =>
            db.StreamConsumerGroupSetPositionAsync(_streamName, targetConsumerName, lastDeliveredId)
        );
        return pendingIds.Count;
    }

    public async Task DeleteGroup(
        string consumerName,
        CancellationToken cancellationToken = default
    )
    {
        var db = await GetDatabase(cancellationToken);
        ValkeyKey[] deadLetterKeys =
        [
            DeadLetterQueueName(consumerName),
            DeadLetterQueueMigratedKey(consumerName),
            RedriveLockKey(consumerName),
        ];
        var deletedDeadLetterKeys = await ValkeyCommandTracing.Trace("DEL", deadLetterKeys[0], () =>
            db.KeyDeleteAsync(deadLetterKeys)
        );
        if (deletedDeadLetterKeys > 0)
        {
            _logger.LogInformation(
                "Deleted the dead-letter queue of consumer {ConsumerGroup}",
                consumerName
            );
        }

        if (await GetGroupInfo(db, consumerName) == null)
        {
            return;
        }
        await ValkeyCommandTracing.Trace("XGROUP DESTROY", _streamName, () =>
            db.StreamDeleteConsumerGroupAsync(_streamName, consumerName)
        );
        _logger.LogInformation(
            "Deleted consumer group {ConsumerGroup} from stream {StreamName}",
            consumerName,
            _streamName
        );
    }

    public async Task<long> CountDeadLetters(
        string consumerName,
        CancellationToken cancellationToken = default
    )
    {
        var db = await GetDatabase(cancellationToken);
        var deadLetterQueue = DeadLetterQueueName(consumerName);
        return await ValkeyCommandTracing.Trace("XLEN", deadLetterQueue, () =>
            db.StreamLengthAsync(deadLetterQueue)
        );
    }

    public async Task RenameDeadLetterQueue(
        string sourceConsumerName,
        string targetConsumerName,
        CancellationToken cancellationToken = default
    )
    {
        var db = await GetDatabase(cancellationToken);
        var source = DeadLetterQueueName(sourceConsumerName);
        var target = DeadLetterQueueName(targetConsumerName);
        var sourceMigratedKey = DeadLetterQueueMigratedKey(sourceConsumerName);
        var targetMigratedKey = DeadLetterQueueMigratedKey(targetConsumerName);

        var hasQueue = await KeyExists(db, source);
        var hasMarker = await KeyExists(db, sourceMigratedKey);
        if (!hasQueue && !hasMarker)
        {
            return;
        }
        if (hasQueue && await KeyExists(db, target))
        {
            throw new InvalidOperationException($"Dead-letter queue {target} already exists.");
        }

        // The queue and its migration marker move in one transaction, so a failure can never leave the
        // queue moved without its marker. The conditions abort it if any key changed since the checks.
        var transaction = db.CreateTransaction();
        transaction.AddCondition(
            hasQueue ? Condition.KeyExists(source) : Condition.KeyNotExists(source)
        );
        transaction.AddCondition(
            hasMarker
                ? Condition.KeyExists(sourceMigratedKey)
                : Condition.KeyNotExists(sourceMigratedKey)
        );
        var commands = new List<Task>();
        if (hasQueue)
        {
            transaction.AddCondition(Condition.KeyNotExists(target));
            commands.Add(transaction.KeyRenameAsync(source, target));
        }
        if (hasMarker)
        {
            commands.Add(transaction.KeyRenameAsync(sourceMigratedKey, targetMigratedKey));
        }

        var committed = await ValkeyCommandTracing.Trace("MULTI", source, () =>
            transaction.ExecuteAsync()
        );
        if (!committed)
        {
            throw new InvalidOperationException(
                $"Dead-letter queue {source} changed while it was being renamed; nothing was moved."
            );
        }
        await Task.WhenAll(commands);

        if (hasQueue)
        {
            _logger.LogInformation(
                "Renamed the dead-letter queue of consumer {SourceConsumerGroup} to {TargetConsumerGroup}",
                sourceConsumerName,
                targetConsumerName
            );
        }
    }

    private static Task<bool> KeyExists(IDatabase db, string key) =>
        ValkeyCommandTracing.Trace("EXISTS", key, () => db.KeyExistsAsync(key));

    // Must match IConstants.Stream.DeadLetterQueueName / DeadLetterQueueMigratedKey / RedriveLockKey in the
    // Arbeidstilsynet.Receiver NuGet package. The hash tag keeps them in the stream's cluster slot.
    private string DeadLetterQueueName(string consumerName) =>
        $"{{{_streamName}}}:dlq:{consumerName}";

    private string DeadLetterQueueMigratedKey(string consumerName) =>
        $"{{{_streamName}}}:dlq-migrated:{consumerName}";

    private string RedriveLockKey(string consumerName) =>
        $"{{{_streamName}}}:redrive-lock:{consumerName}";

    private async Task<HashSet<string>> GetPendingIds(IDatabase db, string consumerName)
    {
        var ids = new HashSet<string>();
        ValkeyValue minId = "-";
        while (true)
        {
            var page = await ValkeyCommandTracing.Trace("XPENDING", _streamName, () =>
                db.StreamPendingMessagesAsync(
                    _streamName,
                    consumerName,
                    PageSize,
                    ValkeyValue.Null,
                    minId
                )
            );
            foreach (var message in page)
            {
                ids.Add(message.MessageId.ToString());
            }
            if (page.Length < PageSize)
            {
                return ids;
            }
            minId = FormatId(NextId(ParseId(page[^1].MessageId.ToString())));
        }
    }

    private async Task<int> CountEntries(IDatabase db, string fromId, string toId)
    {
        var count = 0;
        ValkeyValue minId = fromId;
        while (true)
        {
            var page = await ValkeyCommandTracing.Trace("XRANGE", _streamName, () =>
                db.StreamRangeAsync(_streamName, minId, toId, PageSize)
            );
            count += page.Length;
            if (page.Length < PageSize)
            {
                return count;
            }
            minId = FormatId(NextId(ParseId(page[^1].Id.ToString())));
        }
    }

    private Task<IDatabase> GetDatabase(CancellationToken cancellationToken) =>
        _valkeyConnection.GetDatabaseAsync(cancellationToken);

    private void LogCopied(string source, string target, int pendingMessageCount)
    {
        _logger.LogInformation(
            "Copied consumer group {SourceConsumerGroup} to {TargetConsumerGroup} on stream {StreamName} with {PendingMessageCount} pending messages",
            source,
            target,
            _streamName,
            pendingMessageCount
        );
    }

    private static (ulong Ms, ulong Seq) ParseId(string id)
    {
        var parts = id.Split('-');
        return (ulong.Parse(parts[0]), ulong.Parse(parts[1]));
    }

    private static string FormatId((ulong Ms, ulong Seq) id) => $"{id.Ms}-{id.Seq}";

    private static (ulong Ms, ulong Seq) PreviousId((ulong Ms, ulong Seq) id) =>
        id.Seq > 0 ? (id.Ms, id.Seq - 1) : (id.Ms - 1, ulong.MaxValue);

    private static (ulong Ms, ulong Seq) NextId((ulong Ms, ulong Seq) id) =>
        id.Seq < ulong.MaxValue ? (id.Ms, id.Seq + 1) : (id.Ms + 1, 0);
}
