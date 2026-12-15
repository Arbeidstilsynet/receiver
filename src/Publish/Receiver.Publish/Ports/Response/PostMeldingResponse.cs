namespace Arbeidstilsynet.Receiver.Model.Response;

/// <summary>
/// Response returned after a melding has been received.
/// </summary>
public class PostMeldingResponse
{
    /// <summary>
    /// The unique identifier of the received melding.
    /// </summary>
    public Guid MeldingId { get; set; }
}
