using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Model.Response;

/// <summary>
/// Response containing a single melding.
/// </summary>
public record GetMeldingResponse
{
    /// <summary>
    /// The requested melding.
    /// </summary>
    public Melding? Melding { get; init; }
}
