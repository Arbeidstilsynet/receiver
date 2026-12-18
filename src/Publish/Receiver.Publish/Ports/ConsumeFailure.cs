namespace Arbeidstilsynet.Receiver.Ports.Model;

/// <summary>
/// A melding that could not be consumed, because <see cref="IMeldingerConsumer.ConsumeMelding"/> threw.
/// </summary>
public record ConsumeFailure
{
    /// <summary>
    /// Gets the ID of the melding's entry in the stream it was read from: the dead-letter ID when redriving.
    /// </summary>
    public string MessageId { get; init; } = string.Empty;

    /// <summary>
    /// Gets the unique identifier of the melding.
    /// </summary>
    public Guid MeldingId { get; init; }

    /// <summary>
    /// Gets the traceId of the failed attempt.
    /// </summary>
    public string? TraceId { get; init; }

    /// <summary>
    /// Gets the traceId of the origin trace when the melding was first published.
    /// </summary>
    public string? OriginalTraceId { get; init; }

    /// <summary>
    /// Gets the message of the exception thrown by the consumer.
    /// </summary>
    public string? Error { get; init; }
}
