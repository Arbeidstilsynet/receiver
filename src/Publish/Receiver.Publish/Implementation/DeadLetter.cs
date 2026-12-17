using Arbeidstilsynet.Receiver.Ports;

namespace Arbeidstilsynet.Receiver.Implementation;

/// <summary>
/// An entry in the consumer's dead-letter queue: a melding that failed on the main stream.
/// </summary>
internal record DeadLetter
{
    /// <summary>
    /// The melding's message ID on the main stream.
    /// </summary>
    public required MessageId OriginalId { get; init; }

    /// <summary>
    /// The serialized melding, stored under <see cref="IConstants.Stream.MessageKey"/>.
    /// </summary>
    public required string Payload { get; init; }

    public required long Attempts { get; init; }

    public required string Reason { get; init; }

    public string? Error { get; init; }

    public string? TraceId { get; init; }

    public string? OriginalTraceId { get; init; }
}

internal static class DeadLetterReason
{
    public const string MaxAttempts = "max-attempts";
    public const string Migrated = "migrated";
}

internal static class DeadLetterFields
{
    public const string OriginalId = "original-id";
    public const string Attempts = "attempts";
    public const string Reason = "reason";
    public const string Error = "error";
    public const string FailedAt = "failed-at";
    public const string TraceId = "trace-id";
    public const string OriginalTraceId = "original-trace-id";
}
