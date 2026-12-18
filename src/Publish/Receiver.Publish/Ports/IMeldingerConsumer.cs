using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Ports;

/// <summary>
/// Defines the contract for a consumer application that receives and processes notifications from MeldingerReceiver.
/// Implement this interface to handle new notifications and configure consumer-specific settings.
/// </summary>
public interface IMeldingerConsumer
{
    /// <summary>
    /// Gets the unique application identifier for this consumer.
    /// This should match the application ID used when sending or receiving messages.
    /// </summary>
    public ConsumerManifest ConsumerManifest { get; }

    /// <summary>
    /// Gets the polling interval (in milliseconds) for checking new notifications.
    /// We use pub/sub for sending and receiving messages, so this job runs only as a backup and hence does not need to run high frequently.
    /// If null, the default interval will be used by the receiver (1h).
    /// </summary>
    public int? PollInterval { get; }

    /// <summary>
    /// Gets the maximum number of messages to process concurrently.
    /// If null, defaults to sequential processing (1).
    /// </summary>
    public int? MaxConcurrency { get; }

    /// <summary>
    /// Gets the number of delivery attempts after which a failing melding is moved to the consumer's
    /// dead-letter queue. If null, the default is used (3).
    /// </summary>
    public int? MaxDeliveryAttempts => null;

    /// <summary>
    /// Gets how long (in milliseconds) a failed or unacknowledged melding stays pending before it is
    /// retried, also by another replica. Meldinger that are still being consumed are renewed every third of this
    /// interval, so a long-running <see cref="ConsumeMelding"/> isn't retried concurrently; this interval mainly
    /// determines how fast the meldinger of a stopped replica are retried. If null, the default is used
    /// (120 000 = 2 minutes). Values below 1000 (1 second) are raised to 1000.
    /// </summary>
    public int? RetryAfterMilliseconds => null;

    /// <summary>
    /// Called when a <see cref="Melding"/> are available for this consumer.
    /// Throws an exception when a message could not be consumed.
    /// If an exception is thrown, the message is retried up to <see cref="MaxDeliveryAttempts"/> times
    /// and then moved to the dead-letter queue, from where it can be redriven with <see cref="IMeldingerRedriver"/>.
    /// </summary>
    /// <param name="newMelding">A thus far unhandled <see cref="Melding"/>.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    /// <remarks>Assume that a melding with the same <see cref="Melding.Id"/> can be resubmitted.</remarks>
    public Task ConsumeMelding(Melding newMelding);
}
