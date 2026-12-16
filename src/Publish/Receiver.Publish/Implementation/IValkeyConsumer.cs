global using MessageId = string;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Implementation;

namespace Arbeidstilsynet.Receiver.Ports;

/// <summary>
/// Interface which can be dependency injected to use methods of <see cref="MeldingerReceiver"/>
/// </summary>
internal interface IValkeyConsumer
{
    /// <summary>
    /// Gets all notifications which have not been read yet for the consuming group.
    /// Creates a consuming group if it does not yet exist.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest. Used both for filtering messages and to create a consumer group.</param>
    /// <returns>A dictionary mapping message IDs to unread <see cref="Melding"/> objects.</returns>
    Task<Dictionary<MessageId, Melding>> GetNotificationsAsync(ConsumerManifest consumerManifest);

    /// <summary>
    /// Claims up to one page of pending messages that have been idle for at least <paramref name="minIdle"/>
    /// (failed or abandoned deliveries), so they can be retried.
    /// Unparseable and non-matching entries are acknowledged instead of returned.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest.</param>
    /// <param name="minIdle">The minimum idle time of an entry before it is claimed.</param>
    /// <param name="startId">The cursor returned by the previous call, or <c>0-0</c> to start over.</param>
    Task<ReclaimedMessages> ReclaimPendingMessagesAsync(
        ConsumerManifest consumerManifest,
        TimeSpan minIdle,
        MessageId startId
    );

    /// <summary>
    /// Atomically adds the messages to the consumer's dead-letter stream and acknowledges them on the main stream.
    /// </summary>
    Task DeadLetterAsync(
        ConsumerManifest consumerManifest,
        IReadOnlyCollection<DeadLetter> deadLetters
    );

    /// <summary>
    /// Moves the consumer group's pending entries that have been idle for at least <paramref name="minIdle"/>
    /// to its dead-letter stream. Runs only once per consumer.
    /// </summary>
    /// <returns>The number of moved messages.</returns>
    Task<int> MigratePendingToDeadLetterAsync(ConsumerManifest consumerManifest, TimeSpan minIdle);

    /// <summary>
    /// Gets all meldinger in the consumer's dead-letter stream.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest identifying the consumer.</param>
    /// <returns>A dictionary mapping dead-letter stream IDs to <see cref="Melding"/> objects.</returns>
    Task<Dictionary<MessageId, Melding>> GetPendingMessagesAsync(ConsumerManifest consumerManifest);

    /// <summary>
    /// Gets the number of meldinger in the consumer's dead-letter stream.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest identifying the consumer.</param>
    /// <returns>The dead-letter count, or 0 if the dead-letter stream does not exist.</returns>
    Task<long> GetPendingMessageCountAsync(ConsumerManifest consumerManifest);

    /// <summary>
    /// Removes entries from the consumer's dead-letter stream.
    /// </summary>
    /// <returns>The number of removed entries.</returns>
    Task<long> DeleteDeadLettersAsync(
        ConsumerManifest consumerManifest,
        IEnumerable<MessageId> messageIds
    );

    /// <summary>
    /// Acknowledges a pending message to remove it from the pending messages list for the consuming group.
    /// The message will not be consumed again by the same group. When acknowledged by all groups, it can be deleted.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest.</param>
    /// <param name="messageId">The ID of the message to acknowledge.</param>
    /// <returns>The number of messages that have been acknowledged. Returns 1 if it has been successful in this case.</returns>
    Task<long> AcknowledgeMessageAsync(ConsumerManifest consumerManifest, MessageId messageId);

    /// <summary>
    /// Acknowledges a list of pending message to remove it from the pending messages list for the consuming group.
    /// The messages will not be consumed again by the same group. When acknowledged by all groups, it can be deleted.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest.</param>
    /// <param name="messageIds">The ID of the message to acknowledge.</param>
    /// <returns>The number of messages that have been acknowledged.</returns>
    Task<long> AcknowledgeMessagesAsync(
        ConsumerManifest consumerManifest,
        IEnumerable<MessageId> messageIds
    );
}
