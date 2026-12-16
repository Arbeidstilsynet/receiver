using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports.Model;

namespace Arbeidstilsynet.Receiver.Ports;

/// <summary>
/// Provides methods for inspecting and redriving (reprocessing) the consumer's dead-letter queue: meldinger
/// that failed <see cref="IMeldingerConsumer.MaxDeliveryAttempts"/> times.
/// This interface can be dependency injected to trigger redrive operations for the consumer.
/// </summary>
public interface IMeldingerRedriver
{
    /// <summary>
    /// Attempts to redrive (reprocess) all dead-lettered messages of the consumer.
    /// Successfully processed messages are removed from the dead-letter queue; failed ones stay.
    /// </summary>
    /// <returns>A redrive result which summarizes the operation.</returns>
    Task<RedriveResult> RedrivePendingMessages();

    /// <summary>
    /// Attempts to redrive only the specified dead-lettered messages.
    /// Unknown or already removed IDs are ignored. An empty collection redrives nothing.
    /// </summary>
    /// <param name="messageIds">Dead-letter stream message IDs returned by <see cref="GetPendingMessages"/>, not melding IDs.</param>
    /// <returns>A redrive result which summarizes the selected messages.</returns>
    Task<RedriveResult> RedrivePendingMessages(IReadOnlyCollection<string> messageIds);

    /// <summary>
    /// Gets all dead-lettered messages of the consumer.
    /// </summary>
    /// <returns>A dictionary which maps dead-letter stream message IDs to a received melding.</returns>
    Task<Dictionary<string, Melding>> GetPendingMessages();

    /// <summary>
    /// Removes the provided messages from the dead-letter queue without reprocessing them.
    /// </summary>
    /// <param name="messageIds">Dead-letter stream message IDs to remove.</param>
    /// <returns>Count of removed messages.</returns>
    Task<long> AcknowledgePendingMessages(List<string> messageIds);
}
