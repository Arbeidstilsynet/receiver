using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.MeldingerReceiver.Domain.Logic.Test.fixtures;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;
using Domain.Logic.Test.fixtures;
using MapsterMapper;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Xunit.Microsoft.DependencyInjection.Abstracts;
using CreateMeldingRequest = Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App.CreateMeldingRequest;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Logic.Test;

public class MeldingServiceTests : TestBed<DomainLogicTestFixture>
{
    private static readonly CreateMeldingRequest SampleMeldingRequest = new()
    {
        MeldingId = Guid.NewGuid(),
        Source = MessageSource.Altinn,
        ApplicationReference = "test-app",
        Content = new MainContentAndStructuredData<UploadDocumentRequest>(
            new UploadDocumentRequest
            {
                FileMetadata = new FileMetadata
                {
                    FileName = "main-content.pdf",
                    ContentType = "application/pdf",
                },
                InputStream = new MemoryStream(),
            },
            new UploadDocumentRequest()
            {
                FileMetadata = new FileMetadata
                {
                    FileName = "structured-data.json",
                    ContentType = "application/json",
                },
                InputStream = new MemoryStream(),
            }
        ),
    };

    private readonly IDocumentStorage _documentStorage = Substitute.For<IDocumentStorage>();

    private readonly ILogger<MeldingService> _logger = Substitute.For<ILogger<MeldingService>>();

    private readonly IMeldingRepository _meldingRepository = Substitute.For<IMeldingRepository>();

    private readonly IPostMeldingPersistedAction _postMeldingPersistedAction =
        Substitute.For<IPostMeldingPersistedAction>();

    private readonly MeldingService _sut;
    private readonly IVirusScanService _virusScanService = Substitute.For<IVirusScanService>();

    private readonly ISubscriptionService _subscriptionService =
        Substitute.For<ISubscriptionService>();

    public MeldingServiceTests(ITestOutputHelper testOutputHelper, DomainLogicTestFixture fixture)
        : base(testOutputHelper, fixture)
    {
        _postMeldingPersistedAction.Name.Returns("TestAction");

        var mapper = fixture.GetService<IMapper>(testOutputHelper)!;
        _subscriptionService
            .ShouldMeldingForAppIdBeIgnored(Arg.Any<MessageSource>(), Arg.Any<string>())
            .Returns(Task.FromResult(false));
        _sut = new MeldingService(
            _documentStorage,
            _meldingRepository,
            _virusScanService,
            _subscriptionService,
            [_postMeldingPersistedAction],
            mapper,
            _logger
        );
    }

    [Fact]
    public async Task GetMelding_WhenCalledWithGetMeldingRequest_CallsRepositoryMethodWithCorrectId()
    {
        //arrange
        var request = new GetMeldingRequest { MeldingId = Guid.NewGuid() };
        //act
        await _sut.GetMelding(request, TestContext.Current.CancellationToken);
        //assert
        await _meldingRepository
            .Received(1)
            .GetMelding(request.MeldingId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetMeldingerByShortId_DelegatesToRepository()
    {
        //arrange
        const string shortId = "222222222222";
        var melding = TestData.CreateMeldingFaker().Generate();
        _meldingRepository
            .GetMeldingerByShortId(shortId, Arg.Any<CancellationToken>())
            .Returns([melding]);
        //act
        var result = await _sut.GetMeldingerByShortId(
            shortId,
            TestContext.Current.CancellationToken
        );
        //assert
        await _meldingRepository
            .Received(1)
            .GetMeldingerByShortId(shortId, Arg.Any<CancellationToken>());
        result.ShouldHaveSingleItem().ShouldBe(melding);
    }

    [Fact]
    public async Task GetMeldinger_WhenCalledWithDefaultParameters_CallsRepositoryMethodWithCorrectParameters()
    {
        //arrange
        _meldingRepository
            .GetMeldinger(10)
            .Returns(
                new Domain.Ports.Infrastructure.Dto.PaginationResponse<Melding>
                {
                    PageNumber = 1,
                    PageSize = 10,
                    TotalPages = 1,
                    TotalRecords = 0,
                    Items = [],
                }
            );
        //act
        var result = await _sut.GetMeldinger();
        //assert
        await _meldingRepository.Received(1).GetMeldinger(10);
        result.ShouldBeEquivalentTo(
            new Domain.Ports.App.PaginationResponse<Melding>
            {
                PageNumber = 1,
                PageSize = 10,
                TotalPages = 1,
                TotalRecords = 0,
                Items = [],
            }
        );
    }

    [Fact]
    public async Task ProcessMelding_WhenCalledWithNewPostMeldingRequest_CallsAllRequiredBackendServices()
    {
        //arrange
        var request = SampleMeldingRequest with
        {
            Attachments =
            [
                new UploadDocumentRequest
                {
                    FileMetadata = new FileMetadata
                    {
                        FileName = "attachment.pdf",
                        ContentType = "application/pdf",
                    },
                    InputStream = new MemoryStream(),
                },
            ],
        };
        var mainContent = request.Content.MainContent!;
        var structuredData = request.Content.StructuredData!;
        var mainContentUploadResponse = new UploadResponse
        {
            PersistedDocument = new DocumentStorageDto
            {
                DocumentId = Guid.NewGuid(),
                InternalDocumentReference = "/a/b/c",
                FileName = mainContent.FileMetadata.FileName,
                ContentType = mainContent.FileMetadata.ContentType,
                ScanResult = mainContent.ScanResult,
            },
        };
        var structuredDataUploadResponse = new UploadResponse
        {
            PersistedDocument = new DocumentStorageDto
            {
                DocumentId = Guid.NewGuid(),
                InternalDocumentReference = "/a/b/structured",
                FileName = structuredData.FileMetadata.FileName,
                ContentType = structuredData.FileMetadata.ContentType,
                ScanResult = structuredData.ScanResult,
            },
        };
        var attachmentUploadResponse = new UploadResponse
        {
            PersistedDocument = new DocumentStorageDto
            {
                DocumentId = Guid.NewGuid(),
                InternalDocumentReference = "/a/b/d",
                FileName = request.Attachments[0].FileMetadata.FileName,
                ContentType = request.Attachments[0].FileMetadata.ContentType,
                ScanResult = request.Attachments[0].ScanResult,
            },
        };
        _documentStorage
            .Upload(
                Arg.Is<UploadRequest>(i => i.InputStream == mainContent.InputStream),
                Arg.Any<CancellationToken>()
            )
            .Returns(mainContentUploadResponse);
        _documentStorage
            .Upload(
                Arg.Is<UploadRequest>(i => i.InputStream == structuredData.InputStream),
                Arg.Any<CancellationToken>()
            )
            .Returns(structuredDataUploadResponse);
        _documentStorage
            .Upload(
                Arg.Is<UploadRequest>(i => i.InputStream == request.Attachments[0].InputStream),
                Arg.Any<CancellationToken>()
            )
            .Returns(attachmentUploadResponse);
        MeldingContent<DocumentStorageDto> expectedContent =
            new MainContentAndStructuredData<DocumentStorageDto>(
                mainContentUploadResponse.PersistedDocument,
                structuredDataUploadResponse.PersistedDocument
            );
        //act
        await _sut.ProcessMelding(request, TestContext.Current.CancellationToken);
        //assert
        await _documentStorage
            .Received(3)
            .Upload(Arg.Any<UploadRequest>(), Arg.Any<CancellationToken>());
        await _meldingRepository
            .Received(1)
            .CreateMelding(
                Arg.Is<Domain.Ports.Infrastructure.Dto.CreateMeldingRequest>(i =>
                    i.Id == request.MeldingId
                    && i.ApplicationId == request.ApplicationReference
                    && i.Source == request.Source
                    && i.Content.Equals(expectedContent)
                    && i.AttachmentData[0] == attachmentUploadResponse.PersistedDocument
                    && i.Tags == request.Metadata
                ),
                Arg.Any<CancellationToken>()
            );
        await _postMeldingPersistedAction
            .Received(1)
            .RunPostActionFor(Arg.Any<Melding>(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ProcessMelding_WhenCalledWithAlreadyPersistedMelding_OnlyCallsPostMeldingActions()
    {
        //arrange
        var existingRequest = SampleMeldingRequest with { MeldingId = Guid.NewGuid() };
        _meldingRepository
            .GetMelding(existingRequest.MeldingId, Arg.Any<CancellationToken>())
            .Returns(Substitute.For<Melding>());
        //act
        await _sut.ProcessMelding(existingRequest, TestContext.Current.CancellationToken);
        //assert
        await _documentStorage.DidNotReceiveWithAnyArgs().Upload(default!, default!);
        await _meldingRepository.DidNotReceiveWithAnyArgs().CreateMelding(default!, default!);
        await _postMeldingPersistedAction
            .Received(1)
            .RunPostActionFor(Arg.Any<Melding>(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ProcessMelding_WhenPostMeldingActionThrowsException_ShouldNotThrow()
    {
        // Arrange
        var request = SampleMeldingRequest;
        var mainContent = request.Content.MainContent!;
        var structuredData = request.Content.StructuredData!;
        _postMeldingPersistedAction
            .RunPostActionFor(Arg.Any<Melding>(), TestContext.Current.CancellationToken)
            .Throws(new Exception("Test exception"));

        _meldingRepository
            .CreateMelding(default!, default!)
            .ReturnsForAnyArgs(TestData.CreateMeldingFaker().Generate());

        _documentStorage
            .Upload(
                Arg.Is<UploadRequest>(i => i.InputStream == mainContent.InputStream),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new UploadResponse
                {
                    PersistedDocument = new DocumentStorageDto
                    {
                        DocumentId = Guid.NewGuid(),
                        InternalDocumentReference = "/a/b/c",
                        ContentType = mainContent.FileMetadata.ContentType,
                        FileName = mainContent.FileMetadata.FileName,
                        ScanResult = mainContent.ScanResult,
                    },
                }
            );
        _documentStorage
            .Upload(
                Arg.Is<UploadRequest>(i => i.InputStream == structuredData.InputStream),
                Arg.Any<CancellationToken>()
            )
            .Returns(
                new UploadResponse
                {
                    PersistedDocument = new DocumentStorageDto
                    {
                        DocumentId = Guid.NewGuid(),
                        InternalDocumentReference = "/a/b/structured",
                        ContentType = structuredData.FileMetadata.ContentType,
                        FileName = structuredData.FileMetadata.FileName,
                        ScanResult = structuredData.ScanResult,
                    },
                }
            );

        foreach (var attachement in request.Attachments)
        {
            _documentStorage
                .Upload(
                    Arg.Is<UploadRequest>(i => i.InputStream == attachement.InputStream),
                    Arg.Any<CancellationToken>()
                )
                .Returns(
                    new UploadResponse
                    {
                        PersistedDocument = new DocumentStorageDto
                        {
                            DocumentId = Guid.NewGuid(),
                            InternalDocumentReference = "/a/b/d",
                            ContentType = attachement.FileMetadata.ContentType,
                            FileName = attachement.FileMetadata.FileName,
                            ScanResult = attachement.ScanResult,
                        },
                    }
                );
        }

        // Act & Assert
        _ = _sut.ProcessMelding(request, TestContext.Current.CancellationToken).ShouldNotThrow();

        await _postMeldingPersistedAction
            .Received(1)
            .RunPostActionFor(Arg.Any<Melding>(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ProcessMelding_WhenCalledWithOnlyStructuredData_PersistsStructuredDataOnly()
    {
        //arrange
        var structuredData = SampleMeldingRequest.Content.StructuredData!;
        var request = SampleMeldingRequest with
        {
            Content = new StructuredDataOnly<UploadDocumentRequest>(structuredData),
            Attachments = [],
        };
        var structuredDataUploadResponse = new UploadResponse
        {
            PersistedDocument = new DocumentStorageDto
            {
                DocumentId = Guid.NewGuid(),
                InternalDocumentReference = "/a/b/structured",
                FileName = structuredData.FileMetadata.FileName,
                ContentType = structuredData.FileMetadata.ContentType,
                ScanResult = structuredData.ScanResult,
            },
        };
        _documentStorage
            .Upload(Arg.Any<UploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(structuredDataUploadResponse);
        MeldingContent<DocumentStorageDto> expectedContent =
            new StructuredDataOnly<DocumentStorageDto>(
                structuredDataUploadResponse.PersistedDocument
            );
        //act
        await _sut.ProcessMelding(request, TestContext.Current.CancellationToken);
        //assert
        await _documentStorage
            .Received(1)
            .Upload(Arg.Any<UploadRequest>(), Arg.Any<CancellationToken>());
        await _meldingRepository
            .Received(1)
            .CreateMelding(
                Arg.Is<Domain.Ports.Infrastructure.Dto.CreateMeldingRequest>(i =>
                    i.Id == request.MeldingId
                    && i.ApplicationId == request.ApplicationReference
                    && i.Source == request.Source
                    && i.Content.Equals(expectedContent)
                    && i.AttachmentData.Count == 0
                    && i.Tags == request.Metadata
                ),
                Arg.Any<CancellationToken>()
            );
    }
}
