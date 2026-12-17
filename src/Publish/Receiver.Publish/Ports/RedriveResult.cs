namespace Arbeidstilsynet.Receiver.Ports.Model;

/// <summary>
/// Represents the result of a redrive operation, including counts of successful and unsuccessful attempts,
/// as well as a list of exceptions encountered during the process.
/// </summary>
public record RedriveResult
{
    /// <summary>
    /// Gets the number of successfully redriven items.
    /// </summary>
    public int SuccessfulCount { get; init; }

    /// <summary>
    /// Gets the number of items that failed to redrive.
    /// </summary>
    public int UnsuccessfulCount { get; init; }

    /// <summary>
    /// Gets the dead letters that could not be consumed. They stay in the dead-letter queue.
    /// </summary>
    public List<ConsumeFailure> Failures { get; init; } = [];
}
