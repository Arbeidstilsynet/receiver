using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Microsoft.Extensions.Logging;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Logic.Extensions;

internal static class LoggerExtensions
{
    public static void LogPostActionError(
        this ILogger logger,
        string actionName,
        Melding melding,
        Exception exception
    )
    {
        logger.LogError(
            exception,
            "Action failed: {actionName}, MeldingId: {meldingId}",
            actionName,
            melding.Id
        );
    }

    public static void LogSkippedUnsafeDocuments(
        this ILogger logger,
        Guid meldingId,
        List<Document> unsafeDocuments
    )
    {
        logger.LogWarning(
            "Processing melding with ID: {meldingId}. Skipping unsafe documents: {@unsafeDocuments}",
            meldingId,
            unsafeDocuments
        );
    }

    public static void LogMeldingPersistedConcurrently(this ILogger logger, Guid meldingId)
    {
        logger.LogInformation(
            "Melding {MeldingId} was persisted concurrently by another request; returning the persisted melding.",
            meldingId
        );
    }

    public static void LogOrphanedDocumentNotDeleted(
        this ILogger logger,
        string internalDocumentReference,
        Exception exception
    )
    {
        logger.LogWarning(
            exception,
            "Could not delete the orphaned document {InternalDocumentReference}",
            internalDocumentReference
        );
    }
}
