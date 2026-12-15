using Arbeidstilsynet.MeldingerReceiver.Domain.Data;

namespace Arbeidstilsynet.Receiver.Model.Response;

/// <summary>
/// A paginated list of meldinger.
/// </summary>
public class GetAllMeldingerResponse
{
    /// <summary>
    /// The meldinger on the current page.
    /// </summary>
    public required List<Melding> Items { get; init; }

    /// <summary>
    /// The current page number (1-based).
    /// </summary>
    public required int PageNumber { get; init; }

    /// <summary>
    /// The maximum number of meldinger per page.
    /// </summary>
    public required int PageSize { get; init; }

    /// <summary>
    /// The total number of meldinger across all pages.
    /// </summary>
    public required int TotalRecords { get; init; }

    /// <summary>
    /// The total number of pages.
    /// </summary>
    public required int TotalPages { get; init; }
}
