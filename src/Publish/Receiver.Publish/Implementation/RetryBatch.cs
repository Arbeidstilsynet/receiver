using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Implementation;

/// <summary>
/// Pending meldinger claimed for another attempt, with their delivery count including the current attempt.
/// </summary>
internal record RetryBatch
{
    public required Dictionary<MessageId, Melding> Messages { get; init; }

    public required Dictionary<MessageId, long> DeliveryCounts { get; init; }

    /// <summary>
    /// The cursor for the next call, or <c>0-0</c> when the pending entries list was fully scanned.
    /// </summary>
    public required MessageId NextCursor { get; init; }
}
