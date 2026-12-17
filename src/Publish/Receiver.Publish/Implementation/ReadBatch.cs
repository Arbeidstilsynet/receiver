using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Implementation;

/// <summary>
/// New meldinger read from the main stream.
/// </summary>
internal record ReadBatch
{
    public required Dictionary<MessageId, Melding> Messages { get; init; }

    /// <summary>
    /// Whether the read returned a full page, so more new entries may be waiting. Entries that are not meant for
    /// this consumer are filtered out of <see cref="Messages"/>, so it can be empty while more entries are waiting.
    /// </summary>
    public required bool HasMore { get; init; }
}
