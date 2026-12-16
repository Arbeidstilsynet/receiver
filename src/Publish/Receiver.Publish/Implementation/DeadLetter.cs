using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports;

namespace Arbeidstilsynet.Receiver.Implementation;

/// <summary>
/// A melding that is moved from the main stream to the consumer's dead-letter stream.
/// </summary>
internal record DeadLetter
{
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

/// <summary>
/// Pending meldinger claimed for a retry, with their delivery count including the current attempt.
/// </summary>
internal record ReclaimedMessages
{
    public required Dictionary<MessageId, Melding> Messages { get; init; }

    public required Dictionary<MessageId, long> DeliveryCounts { get; init; }

    /// <summary>
    /// The cursor for the next call, or <c>0-0</c> when the pending entries list was fully scanned.
    /// </summary>
    public required MessageId NextStartId { get; init; }
}

internal record DeliverySettings(int MaxAttempts, TimeSpan RetryMinIdle)
{
    public const int DefaultMaxAttempts = 3;
    public static readonly TimeSpan DefaultRetryMinIdle = TimeSpan.FromMinutes(2);

    public static DeliverySettings From(IMeldingerConsumer consumer) =>
        new(
            Math.Max(1, consumer.MaxDeliveryAttempts ?? DefaultMaxAttempts),
            consumer.RetryMinIdleTime is { } ms
                ? TimeSpan.FromMilliseconds(Math.Max(1, ms))
                : DefaultRetryMinIdle
        );
}

internal static class StreamIds
{
    public const string Start = "0-0";

    public static (ulong Ms, ulong Seq) Parse(string id)
    {
        var parts = id.Split('-');
        return (ulong.Parse(parts[0]), ulong.Parse(parts[1]));
    }

    public static string Next(string id)
    {
        var (ms, seq) = Parse(id);
        return seq < ulong.MaxValue ? $"{ms}-{seq + 1}" : $"{ms + 1}-0";
    }
}
