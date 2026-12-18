using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports.Model;

namespace Arbeidstilsynet.Receiver.Ports;

/// <summary>
/// Inspects, redrives (reprocesses) and deletes the consumer's dead letters: meldinger that failed
/// <see cref="IMeldingerConsumer.MaxDeliveryAttempts"/> times and were moved to its dead-letter queue.
/// Dead letters are identified by their dead-letter ID (the keys returned by <see cref="GetDeadLetters"/>),
/// not by melding ID.
/// </summary>
public interface IMeldingerRedriver
{
    /// <summary>
    /// Gets all dead letters of the consumer.
    /// </summary>
    /// <returns>A dictionary which maps dead-letter IDs to their melding.</returns>
    Task<Dictionary<string, Melding>> GetDeadLetters();

    /// <summary>
    /// Redrives all dead letters of the consumer.
    /// Successfully consumed dead letters are deleted; failed ones stay in the dead-letter queue. If the redrive lock
    /// is lost meanwhile (e.g. because Valkey was unavailable), the redrive stops and the remaining dead letters,
    /// including consumed ones, stay in the dead-letter queue and are reported as failures.
    /// </summary>
    /// <returns>A redrive result which summarizes the operation.</returns>
    /// <exception cref="Arbeidstilsynet.Receiver.Model.RedriveInProgressException">Another redrive of the consumer is running.</exception>
    Task<RedriveResult> RedriveDeadLetters();

    /// <summary>
    /// Redrives only the specified dead letters.
    /// Unknown or already deleted IDs are ignored. An empty collection redrives nothing.
    /// </summary>
    /// <param name="deadLetterIds">Dead-letter IDs returned by <see cref="GetDeadLetters"/>.</param>
    /// <returns>A redrive result which summarizes the selected dead letters.</returns>
    /// <exception cref="Arbeidstilsynet.Receiver.Model.RedriveInProgressException">Another redrive of the consumer is running.</exception>
    Task<RedriveResult> RedriveDeadLetters(IReadOnlyCollection<string> deadLetterIds);

    /// <summary>
    /// Deletes the specified dead letters without consuming them.
    /// Unknown or already deleted IDs are ignored. An empty collection deletes nothing.
    /// </summary>
    /// <param name="deadLetterIds">Dead-letter IDs returned by <see cref="GetDeadLetters"/>.</param>
    /// <returns>The number of deleted dead letters.</returns>
    Task<long> DeleteDeadLetters(IReadOnlyCollection<string> deadLetterIds);
}
