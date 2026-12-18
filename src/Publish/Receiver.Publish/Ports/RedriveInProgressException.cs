namespace Arbeidstilsynet.Receiver.Model;

/// <summary>
/// Thrown by <see cref="Ports.IMeldingerRedriver"/> when another redrive of the consumer's dead letters is still
/// running, e.g. on another replica. Redriving the same dead letters concurrently would consume them twice.
/// </summary>
public class RedriveInProgressException : Exception
{
    /// <summary>
    /// Creates a new <see cref="RedriveInProgressException"/>.
    /// </summary>
    /// <param name="consumerName">The consumer whose dead letters are being redriven.</param>
    public RedriveInProgressException(string consumerName)
        : base($"The dead letters of consumer '{consumerName}' are already being redriven.")
    {
        ConsumerName = consumerName;
    }

    /// <summary>
    /// The consumer whose dead letters are being redriven.
    /// </summary>
    public string ConsumerName { get; }
}
