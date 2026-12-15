using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Model.Response;

/// <summary>
/// Response containing all documents that belong to a melding.
/// </summary>
public record GetAllDocumentsResponse
{
    /// <summary>
    /// The documents of the melding.
    /// </summary>
    public List<Document> Documents { get; init; } = [];
}
