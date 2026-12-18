namespace Arbeidstilsynet.MeldingerReceiver.Domain.Data;

/// <summary>
/// Represents a message (melding) received by the system.
/// </summary>
public record Melding
{
    public required Guid Id { get; init; }
    public required MessageSource Source { get; init; }

    public required string ApplicationId { get; init; }

    public required DateTime ReceivedAt { get; init; }

    public Dictionary<string, string> Tags { get; init; } = []; // Fylt ut av avsender
    public Dictionary<string, string> InternalTags { get; init; } = []; // Fylles ut her i denne applikasjonen

    /// <summary>
    /// The IDs of the main content document (human-readable, e.g. a PDF form) and/or the structured data document (JSON).
    /// A melding always has at least one of them, and may have both.
    /// </summary>
    public required MeldingContent<Guid> Content { get; init; }

    /// <summary>
    /// A list of IDs of attachment documents associated with this melding. These are typically additional documents that provide supplementary information about the melding. This field is optional, as some <see cref="Melding"/>s may not have any attachments.
    /// </summary>
    public List<Guid> AttachmentIds { get; init; } = [];
}
