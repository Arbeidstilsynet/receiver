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
    /// Reads new meldinger from the main stream for the consumer group, creating the group if needed.
    /// Read meldinger stay pending until they are acknowledged or moved to the dead-letter queue.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest. Used both for filtering messages and to create a consumer group.</param>
    /// <returns>A dictionary mapping main stream message IDs to new <see cref="Melding"/> objects.</returns>
    Task<Dictionary<MessageId, Melding>> ReadNewAsync(ConsumerManifest consumerManifest);

    /// <summary>
    /// Claims up to one page of pending meldinger that have been idle for at least <paramref name="minIdle"/>
    /// (failed or abandoned attempts), so they can be retried.
    /// Unparseable and non-matching entries are acknowledged instead of returned.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest.</param>
    /// <param name="minIdle">The minimum idle time of an entry before it is claimed.</param>
    /// <param name="cursor">The <see cref="RetryBatch.NextCursor"/> of the previous call, or <c>0-0</c> to start over.</param>
    Task<RetryBatch> ClaimRetriesAsync(
        ConsumerManifest consumerManifest,
        TimeSpan minIdle,
        MessageId cursor
    );

    /// <summary>
    /// Moves meldinger to the consumer's dead-letter queue: adds them to the queue and acknowledges them on the
    /// main stream in one transaction.
    /// </summary>
    Task MoveToDeadLetterQueueAsync(
        ConsumerManifest consumerManifest,
        IReadOnlyCollection<DeadLetter> deadLetters
    );

    /// <summary>
    /// One-time upgrade from 1.x, where pending meldinger acted as the dead-letter queue: moves pending meldinger
    /// that have been idle for at least <paramref name="minIdle"/> to the dead-letter queue. Does nothing after
    /// the first run for the consumer.
    /// </summary>
    /// <returns>The number of moved meldinger.</returns>
    Task<int> MigrateLegacyPendingAsync(ConsumerManifest consumerManifest, TimeSpan minIdle);

    /// <summary>
    /// Gets all dead letters of the consumer.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest identifying the consumer.</param>
    /// <returns>A dictionary mapping dead-letter IDs to <see cref="Melding"/> objects.</returns>
    Task<Dictionary<MessageId, Melding>> GetDeadLettersAsync(ConsumerManifest consumerManifest);

    /// <summary>
    /// Counts the dead letters of the consumer.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest identifying the consumer.</param>
    /// <returns>The number of dead letters, or 0 if the dead-letter queue does not exist.</returns>
    Task<long> CountDeadLettersAsync(ConsumerManifest consumerManifest);

    /// <summary>
    /// Deletes dead letters from the consumer's dead-letter queue.
    /// </summary>
    /// <returns>The number of deleted dead letters.</returns>
    Task<long> DeleteDeadLettersAsync(
        ConsumerManifest consumerManifest,
        IEnumerable<MessageId> deadLetterIds
    );

    /// <summary>
    /// Acknowledges a pending melding on the main stream, removing it from the consumer group's pending list.
    /// The message will not be consumed again by the same group. When acknowledged by all groups, it can be deleted.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest.</param>
    /// <param name="messageId">The ID of the message to acknowledge.</param>
    /// <returns>The number of messages that have been acknowledged. Returns 1 if it has been successful in this case.</returns>
    Task<long> AcknowledgeMessageAsync(ConsumerManifest consumerManifest, MessageId messageId);

    /// <summary>
    /// Acknowledges pending meldinger on the main stream, removing them from the consumer group's pending list.
    /// The messages will not be consumed again by the same group. When acknowledged by all groups, it can be deleted.
    /// </summary>
    /// <param name="consumerManifest">The consumer manifest.</param>
    /// <param name="messageIds">The main stream IDs of the meldinger to acknowledge.</param>
    /// <returns>The number of messages that have been acknowledged.</returns>
    Task<long> AcknowledgeMessagesAsync(
        ConsumerManifest consumerManifest,
        IEnumerable<MessageId> messageIds
    );
}
