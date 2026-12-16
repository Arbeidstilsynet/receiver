using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;

/// <summary>
/// Manages the per-consumer read state on the melding notification stream (one consumer group per
/// consumer name).
/// </summary>
public interface IConsumerGroupService
{
    /// <summary>
    /// Returns null when no consumer group exists for the consumer.
    /// </summary>
    Task<ConsumerGroupInfo?> GetGroupInfo(
        string consumerName,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Creates the target consumer group with the same last delivered id and the same pending
    /// (unacknowledged) messages as the source group. If the source group does not exist, the target
    /// group starts at the end of the stream.
    /// </summary>
    Task CopyGroup(
        string sourceConsumerName,
        string targetConsumerName,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Destroys the consumer group together with the consumer's dead-letter queue. Does nothing if
    /// neither exists.
    /// </summary>
    Task DeleteGroup(string consumerName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the number of messages in the consumer's dead-letter queue (0 if it does not exist).
    /// </summary>
    Task<long> GetDeadLetterCount(
        string consumerName,
        CancellationToken cancellationToken = default
    );

    /// <summary>
    /// Moves the source consumer's dead-letter queue (and its migration state) to the target consumer.
    /// Does nothing if the source has no dead-letter queue. Throws if the target already has one.
    /// </summary>
    Task MoveDeadLetters(
        string sourceConsumerName,
        string targetConsumerName,
        CancellationToken cancellationToken = default
    );
}
