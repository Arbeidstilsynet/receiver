using System.Diagnostics;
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

    internal static readonly TimeSpan GroupCreationLockExpiry = TimeSpan.FromMinutes(1);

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
        var oldestPending = pendingIds.Select(StreamId.Parse).Min();
        await ValkeyCommandTracing.Trace("XGROUP CREATE", _streamName, () =>
            db.StreamCreateConsumerGroupAsync(
                _streamName,
                targetConsumerName,
                oldestPending.Previous().ToString()
            )
        );
        onCreated();

        var toDeliver = await CountEntries(db, oldestPending.ToString(), lastDeliveredId);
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

    public async Task<StreamTrimResult> TrimAcknowledged(
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default
    )
    {
        var db = await GetDatabase(cancellationToken);
        if (!await KeyExists(db, _streamName))
        {
            return new StreamTrimResult { DeletedCount = 0, BlockingConsumerGroups = [] };
        }

        // Consumer replicas create their groups at the start of the stream without the subscriptions lock. They
        // only do so while this lock doesn't exist, so no group can appear between reading the groups and trimming.
        var lockToken = await AcquireGroupCreationLock(db, cancellationToken);
        try
        {
            var ageCutoff = StreamId.FirstAt(olderThan);
            var blockingGroups = new List<(string Name, StreamId FirstNeeded)>();
            foreach (var group in await GetGroups(db))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var firstNeeded = await FirstEntryNeededBy(db, group);
                // A group only holds back the trim if it still needs an entry older than the age cut-off.
                if (await HasEntriesBetween(db, firstNeeded, ageCutoff))
                {
                    blockingGroups.Add((group.Name, firstNeeded));
                }
            }

            var cutoff = blockingGroups.Select(g => g.FirstNeeded).Append(ageCutoff).Min();
            var deleted = await TrimBefore(db, cutoff, lockToken);
            return new StreamTrimResult
            {
                DeletedCount = deleted,
                BlockingConsumerGroups = blockingGroups.Select(g => g.Name).ToList(),
            };
        }
        finally
        {
            await ReleaseGroupCreationLock(db, lockToken);
        }
    }

    private async Task<string> AcquireGroupCreationLock(
        IDatabase db,
        CancellationToken cancellationToken
    )
    {
        var token = Guid.NewGuid().ToString("N");
        var waited = Stopwatch.StartNew();
        while (
            !await ValkeyCommandTracing.Trace("SET", GroupCreationLockKey, () =>
                db.StringSetAsync(
                    GroupCreationLockKey,
                    token,
                    GroupCreationLockExpiry,
                    When.NotExists
                )
            )
        )
        {
            if (waited.Elapsed >= GroupCreationLockExpiry)
            {
                throw new TimeoutException(
                    $"The lock {GroupCreationLockKey} was not acquired within {GroupCreationLockExpiry}."
                );
            }
            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
        return token;
    }

    private async Task ReleaseGroupCreationLock(IDatabase db, string token)
    {
        // Only delete the lock if it is still ours; it may have expired and been taken by another run.
        var transaction = db.CreateTransaction();
        transaction.AddCondition(Condition.StringEqual(GroupCreationLockKey, token));
        _ = transaction.KeyDeleteAsync(GroupCreationLockKey);
        await ValkeyCommandTracing.Trace("MULTI", GroupCreationLockKey, () =>
            transaction.ExecuteAsync()
        );
    }

    private async Task<StreamGroupInfo[]> GetGroups(IDatabase db) =>
        await ValkeyCommandTracing.Trace("XINFO GROUPS", _streamName, () =>
            db.StreamGroupInfoAsync(_streamName)
        );

    /// <summary>
    /// The oldest entry the group has not acknowledged: its oldest pending entry, or else the first entry after
    /// the last one delivered to it.
    /// </summary>
    private async Task<StreamId> FirstEntryNeededBy(IDatabase db, StreamGroupInfo group)
    {
        if (group.PendingMessageCount == 0)
        {
            return StreamId.Parse(group.LastDeliveredId ?? StreamId.Zero.ToString()).Next();
        }
        var pending = await ValkeyCommandTracing.Trace("XPENDING", _streamName, () =>
            db.StreamPendingAsync(_streamName, group.Name)
        );
        return pending.PendingMessageCount == 0
            ? StreamId.Parse(group.LastDeliveredId ?? StreamId.Zero.ToString()).Next()
            : StreamId.Parse(pending.LowestPendingMessageId.ToString());
    }

    /// <summary>
    /// Whether the stream has an entry in [<paramref name="from"/>, <paramref name="toExclusive"/>).
    /// </summary>
    private async Task<bool> HasEntriesBetween(IDatabase db, StreamId from, StreamId toExclusive)
    {
        if (from >= toExclusive)
        {
            return false;
        }
        var entries = await ValkeyCommandTracing.Trace("XRANGE", _streamName, () =>
            db.StreamRangeAsync(_streamName, from.ToString(), toExclusive.Previous().ToString(), 1)
        );
        return entries.Length > 0;
    }

    private async Task<long> TrimBefore(IDatabase db, StreamId minId, string lockToken)
    {
        // Trim only while the lock is still ours: once it expired, consumer groups may have been created since the
        // cut-off was computed.
        var transaction = db.CreateTransaction();
        transaction.AddCondition(Condition.StringEqual(GroupCreationLockKey, lockToken));
        var trim = transaction.StreamTrimByMinIdAsync(
            _streamName,
            minId.ToString(),
            useApproximateMaxLength: false
        );
        if (
            !await ValkeyCommandTracing.Trace("MULTI", _streamName, () =>
                transaction.ExecuteAsync()
            )
        )
        {
            throw new TimeoutException(
                $"The lock {GroupCreationLockKey} expired before stream {_streamName} was trimmed; nothing was trimmed."
            );
        }
        var deleted = await trim;
        _logger.LogInformation(
            "Trimmed {DeletedCount} entries before {MinId} from stream {StreamName}",
            deleted,
            minId.ToString(),
            _streamName
        );
        return deleted;
    }

    // Must match IConstants.Stream.DeadLetterQueueName / DeadLetterQueueMigratedKey / RedriveLockKey in the
    // Arbeidstilsynet.Receiver NuGet package. The hash tag keeps them in the stream's cluster slot.
    private string DeadLetterQueueName(string consumerName) =>
        $"{{{_streamName}}}:dlq:{consumerName}";

    private string DeadLetterQueueMigratedKey(string consumerName) =>
        $"{{{_streamName}}}:dlq-migrated:{consumerName}";

    private string RedriveLockKey(string consumerName) =>
        $"{{{_streamName}}}:redrive-lock:{consumerName}";

    // Must match IConstants.Stream.GroupCreationLockKey in the Arbeidstilsynet.Receiver NuGet package.
    private string GroupCreationLockKey => $"{{{_streamName}}}:group-creation-lock";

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
            minId = StreamId.Parse(page[^1].MessageId.ToString()).Next().ToString();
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
            minId = StreamId.Parse(page[^1].Id.ToString()).Next().ToString();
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
}
