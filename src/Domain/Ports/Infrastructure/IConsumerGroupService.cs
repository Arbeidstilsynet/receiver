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
    /// Destroys the consumer group. Does nothing if it does not exist.
    /// </summary>
    Task DeleteGroup(string consumerName, CancellationToken cancellationToken = default);
}
