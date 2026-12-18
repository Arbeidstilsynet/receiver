namespace Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;

/// <summary>
/// Thrown when a melding (or one of its documents) could not be created because it was persisted concurrently,
/// e.g. by another replica processing the same Altinn instance.
/// </summary>
public class MeldingAlreadyExistsException(Guid meldingId, Exception? innerException = null)
    : Exception($"Melding {meldingId} was already persisted.", innerException)
{
    public Guid MeldingId { get; } = meldingId;
}
