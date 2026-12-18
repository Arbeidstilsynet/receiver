namespace Arbeidstilsynet.Receiver.Ports;

/// <summary>
/// Constants shared between the receiver service and its consumers.
/// </summary>
public interface IConstants
{
    /// <summary>
    /// Constants describing the valkey stream that meldinger are published to.
    /// </summary>
    public interface Stream
    {
        /// <summary>
        /// The field name under which a received melding is stored in a stream entry.
        /// </summary>
        public const string MessageKey = "melding-received";

        /// <summary>
        /// The name of the valkey stream meldinger are published to.
        /// </summary>
        public const string StreamName = "meldinger-receiver";

        /// <summary>
        /// Returns the name of the consumer's dead-letter queue (a Valkey stream). The hash tag keeps it in the same
        /// cluster slot as <see cref="StreamName"/>, so both can be updated in one transaction.
        /// </summary>
        /// <param name="consumerName">The consumer (group) name.</param>
        public static string DeadLetterQueueName(string consumerName) =>
            $"{{{StreamName}}}:dlq:{consumerName}";

        /// <summary>
        /// Returns the key marking that the consumer's pending meldinger from 1.x were moved to its
        /// dead-letter queue.
        /// </summary>
        /// <param name="consumerName">The consumer (group) name.</param>
        public static string DeadLetterQueueMigratedKey(string consumerName) =>
            $"{{{StreamName}}}:dlq-migrated:{consumerName}";

        /// <summary>
        /// Returns the key of the lock that prevents concurrent redrives of the consumer's dead letters.
        /// </summary>
        /// <param name="consumerName">The consumer (group) name.</param>
        public static string RedriveLockKey(string consumerName) =>
            $"{{{StreamName}}}:redrive-lock:{consumerName}";

        /// <summary>
        /// The key the receiver's stream retention holds while it reads the consumer groups and trims the stream.
        /// Consumer groups are only created while it does not exist, so retention never misses a new group.
        /// </summary>
        internal const string GroupCreationLockKey = $"{{{StreamName}}}:group-creation-lock";
    }

    /// <summary>
    /// Reserved for API route constants of the receiver service.
    /// </summary>
    public interface ApiRoutes { }
}
