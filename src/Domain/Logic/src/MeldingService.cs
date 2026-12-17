using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.MeldingerReceiver.Domain.Logic.Extensions;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;
using MapsterMapper;
using Microsoft.Extensions.Logging;
using CreateMeldingRequest = Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App.CreateMeldingRequest;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Logic;

internal class MeldingService : IMeldingService
{
    private readonly IDocumentStorage _documentStorage;
    private readonly IMeldingRepository _meldingRepository;
    private readonly IVirusScanService _virusScanService;
    private readonly ISubscriptionService _subscriptionService;
    private readonly IEnumerable<IPostMeldingPersistedAction> _postMeldingActions;
    private readonly IMapper _mapper;
    private readonly ILogger<MeldingService> _logger;

    public MeldingService(
        IDocumentStorage documentStorage,
        IMeldingRepository meldingRepository,
        IVirusScanService virusScanService,
        ISubscriptionService subscriptionService,
        IEnumerable<IPostMeldingPersistedAction> postMeldingActions,
        IMapper mapper,
        ILogger<MeldingService> logger
    )
    {
        _documentStorage = documentStorage;
        _meldingRepository = meldingRepository;
        _virusScanService = virusScanService;
        _subscriptionService = subscriptionService;
        _postMeldingActions = postMeldingActions;
        _mapper = mapper;
        _logger = logger;
    }

    public async Task<Melding> ProcessMelding(
        CreateMeldingRequest request,
        CancellationToken cancellationToken
    )
    {
        var meldingId = request.MeldingId;
        _logger.LogInformation("Received request to process melding for {MeldingId}", meldingId);
        if (
            await _subscriptionService.ShouldMeldingForAppIdBeIgnored(
                request.Source,
                request.ApplicationReference
            )
        )
        {
            throw new InvalidOperationException(
                $"""
                Tried to receive a melding where we do not have a registered consumer yet. 
                This exception occured because the setting `AllowOnlyRegisteredApps` is true 
                and we do not have a matching registration for appId: {request.ApplicationReference} with messageSource: {request.Source} yet.
                """
            );
        }
        var existingMelding = await _meldingRepository.GetMelding(meldingId, cancellationToken);
        if (existingMelding != null)
        {
            await RunPostActions(existingMelding, cancellationToken);
            return existingMelding;
        }

        // upload documents
        var (mainDocumentUpload, structuredDocumentUpload, attachmentUploads) =
            await UploadDocuments(meldingId, request, cancellationToken);

        // create and persist melding
        var createMeldingRequest = new Domain.Ports.Infrastructure.Dto.CreateMeldingRequest
        {
            Id = meldingId,
            Source = request.Source,
            ApplicationId = request.ApplicationReference,
            ReceivedAt = DateTime.UtcNow,
            MainDocumentData = mainDocumentUpload?.PersistedDocument,
            StructuredData = structuredDocumentUpload?.PersistedDocument,
            AttachmentData = attachmentUploads.Select(a => a.PersistedDocument).ToList(),
            Tags = request.Metadata,
        };
        Melding melding;
        try
        {
            melding = await _meldingRepository.CreateMelding(
                createMeldingRequest,
                cancellationToken
            );
        }
        catch (MeldingAlreadyExistsException e)
        {
            // Another request (e.g. the recovery job on another replica) persisted the same melding meanwhile.
            var concurrentMelding = await _meldingRepository.GetMelding(
                meldingId,
                cancellationToken
            )
                ?? throw new InvalidOperationException(
                    $"Melding {meldingId} was reported as existing but could not be loaded.",
                    e
                );
            _logger.LogMeldingPersistedConcurrently(meldingId);
            await DeleteUploadsNotPartOf(
                concurrentMelding,
                [mainDocumentUpload, structuredDocumentUpload, .. attachmentUploads],
                cancellationToken
            );
            // Like for an already persisted melding, the post actions run again (at-least-once), so the melding is
            // notified even if the other request fails before running them.
            melding = concurrentMelding;
        }

        await RunPostActions(melding, cancellationToken);
        return melding;
    }

    private async Task DeleteUploadsNotPartOf(
        Melding melding,
        IEnumerable<UploadResponse?> uploads,
        CancellationToken cancellationToken
    )
    {
        HashSet<Guid> persistedDocumentIds =
        [
            .. melding.AttachmentIds,
            .. new[] { melding.MainContentId, melding.StructuredDataId }.OfType<Guid>(),
        ];
        foreach (var upload in uploads.OfType<UploadResponse>())
        {
            // Uploads with the same document ID were written to the same object as the persisted document.
            if (persistedDocumentIds.Contains(upload.PersistedDocument.DocumentId))
            {
                continue;
            }
            try
            {
                await _documentStorage.Delete(
                    upload.PersistedDocument.InternalDocumentReference,
                    cancellationToken
                );
            }
            catch (Exception e)
            {
                _logger.LogOrphanedDocumentNotDeleted(
                    upload.PersistedDocument.InternalDocumentReference,
                    e
                );
            }
        }
    }

    public async Task<Melding?> GetMelding(
        GetMeldingRequest request,
        CancellationToken cancellationToken
    )
    {
        return await _meldingRepository.GetMelding(request.MeldingId, cancellationToken);
    }

    public async Task<IReadOnlyList<Melding>> GetMeldingerByShortId(
        string shortId,
        CancellationToken cancellationToken
    )
    {
        return await _meldingRepository.GetMeldingerByShortId(shortId, cancellationToken);
    }

    public async Task<Domain.Ports.App.PaginationResponse<Melding>> GetMeldinger(
        int? pageNumber = 1,
        int? pageSize = 10
    )
    {
        return _mapper.Map<Domain.Ports.App.PaginationResponse<Melding>>(
            await _meldingRepository.GetMeldinger(pageSize ?? 10, pageNumber ?? 1)
        );
    }

    private async Task<(
        UploadResponse? mainDocumentUpload,
        UploadResponse? structuredDocumentUpload,
        List<UploadResponse> attachmentUploads
    )> UploadDocuments(
        Guid meldingId,
        CreateMeldingRequest request,
        CancellationToken cancellationToken
    )
    {
        using var activity = Tracer.Source.StartActivity();
        var mainContentUploadRequest = request.MainContent?.ToUploadRequest(meldingId);
        var mainDocumentUpload =
            mainContentUploadRequest == null
                ? null
                : await ProcessUploadRequest(mainContentUploadRequest, cancellationToken);

        var structuredDataUploadRequest = request.StructuredData?.ToUploadRequest(meldingId);
        var structuredDocumentUpload =
            structuredDataUploadRequest == null
                ? null
                : await ProcessUploadRequest(structuredDataUploadRequest, cancellationToken);

        List<UploadResponse> attachmentUploads = [];
        // Process attachments one at a time to avoid loading all streams into memory at once
        foreach (var attachment in request.Attachments)
        {
            var uploadRequest = attachment.ToUploadRequest(meldingId);
            var uploadResponse = await ProcessUploadRequest(uploadRequest, cancellationToken);
            attachmentUploads.Add(uploadResponse);
        }
        return (mainDocumentUpload, structuredDocumentUpload, attachmentUploads);
    }

    private async Task RunPostActions(Melding melding, CancellationToken cancellationToken)
    {
        using var activity = Tracer.Source.StartActivity("Executing Post Actions");
        // Later actions depend on earlier ones (e.g. Altinn completion on the notification), so a failure skips the
        // rest. The melding is then processed again by a retry or the recovery job.
        foreach (var action in _postMeldingActions)
        {
            try
            {
                await action.RunPostActionFor(melding, cancellationToken);
            }
            catch (Exception exception)
            {
                _logger.LogPostActionError(action.Name, melding, exception);
                return;
            }
        }
    }

    private async Task<UploadResponse> ProcessUploadRequest(
        UploadRequest uploadRequest,
        CancellationToken cancellationToken
    )
    {
        var uploadResult = await _documentStorage.Upload(
            uploadRequest,
            cancellationToken: cancellationToken
        );
        if (uploadRequest.Document.ScanResult != DocumentScanResult.Clean)
        {
            var scanResult = await _virusScanService.ScanForVirus(uploadResult, cancellationToken);

            uploadResult.PersistedDocument.ScanResult = scanResult;
        }

        return uploadResult;
    }
}
