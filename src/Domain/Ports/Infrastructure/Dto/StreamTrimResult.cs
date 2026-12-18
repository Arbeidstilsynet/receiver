namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;

public record StreamTrimResult
{
    public required long DeletedCount { get; init; }

    /// <summary>
    /// Consumer groups with pending (unacknowledged) or undelivered entries older than the cut-off, which kept
    /// those entries (and everything after them) from being deleted.
    /// </summary>
    public required IReadOnlyList<string> BlockingConsumerGroups { get; init; }
}
