using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Model.Response;

/// <summary>
/// Response containing a single melding.
/// </summary>
public record GetMeldingResponse
{
    /// <summary>
    /// The requested melding, or <c>null</c> if it was not found.
    /// </summary>
    public Melding? Melding { get; init; }
}
