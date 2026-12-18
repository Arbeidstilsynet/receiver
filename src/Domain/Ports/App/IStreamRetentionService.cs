namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;

public interface IStreamRetentionService
{
    /// <summary>
    /// Deletes acknowledged melding notifications that are older than the configured retention.
    /// Safe to call concurrently from several replicas.
    /// </summary>
    /// <returns>Null when retention is disabled or the run was skipped because the lock was busy.</returns>
    Task<StreamRetentionResult?> ApplyRetention(CancellationToken cancellationToken = default);
}

public record StreamRetentionResult
{
    public required long DeletedCount { get; init; }

    /// <summary>
    /// Consumer groups whose unacknowledged or undelivered entries are older than the retention.
    /// </summary>
    public required IReadOnlyList<string> BlockingConsumerGroups { get; init; }
}
