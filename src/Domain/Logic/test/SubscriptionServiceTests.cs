using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data.Exceptions;
using Arbeidstilsynet.MeldingerReceiver.Domain.Logic.DependencyInjection;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.App;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Logic.Test;

public class SubscriptionServiceTests
{
    private readonly ISubscriptionService _sut;
    private readonly ISubscriptionsRepository _subscriptionRepository;
    private readonly IAltinnRegistrationService _altinnRegistrationService;
    private readonly IConsumerGroupService _consumerGroupService;
    private readonly DomainConfiguration _domainConfiguration;

    public SubscriptionServiceTests()
    {
        _subscriptionRepository = Substitute.For<ISubscriptionsRepository>();
        _altinnRegistrationService = Substitute.For<IAltinnRegistrationService>();
        _domainConfiguration = Substitute.For<DomainConfiguration>();
        _consumerGroupService = Substitute.For<IConsumerGroupService>();

        _sut = new SubscriptionService(
            _altinnRegistrationService,
            _subscriptionRepository,
            _consumerGroupService,
            Substitute.For<IDistributedLock>(),
            Options.Create(_domainConfiguration),
            NullLogger<SubscriptionService>.Instance
        );

        // Default behavior: Altinn registration succeeds
        _altinnRegistrationService
            .RegisterAltinnApplication(Arg.Any<string>())
            .Returns(Task.FromResult(Substitute.For<AltinnEventsSubscription>()));
    }

    #region Test Data Builders

    private static class TestData
    {
        public static AppRegistration CreateAltinnAppRegistration(
            string appId = "test-altinn-app"
        ) => new AppRegistration { MessageSource = MessageSource.Altinn, AppId = appId };

        public static AppRegistration CreateApiAppRegistration(string appId = "test-api-app") =>
            new AppRegistration { MessageSource = MessageSource.Api, AppId = appId };

        public static ConsumerManifest CreateConsumerManifest(
            string consumerName,
            params AppRegistration[] appRegistrations
        ) =>
            new ConsumerManifest
            {
                ConsumerName = consumerName,
                AppRegistrations = appRegistrations.ToList(),
            };

        public static AltinnConnection CreateAltinnConnection(
            string altinnAppId,
            Guid? internalId = null,
            int? subscriptionId = null
        ) =>
            new AltinnConnection
            {
                AltinnAppId = altinnAppId,
                InternalId = internalId ?? Guid.NewGuid(),
                SubscriptionId = subscriptionId,
            };
    }

    #endregion

    #region ShouldMeldingForAppIdBeIgnored Tests

    [Fact]
    public async Task ShouldMeldingForAppIdBeIgnored_WhenDomainSettingIsDisabled_ReturnsFalse()
    {
        // Arrange
        _domainConfiguration.AllowOnlyRegisteredApps.Returns(false);
        var appRegistration = TestData.CreateAltinnAppRegistration();
        _subscriptionRepository
            .GetActiveAppRegistration(MessageSource.Altinn, "any-app")
            .Returns(appRegistration);

        // Act
        var result = await _sut.ShouldMeldingForAppIdBeIgnored(MessageSource.Altinn, "any-app");

        // Assert
        result.ShouldBeFalse();
    }

    [Fact]
    public async Task ShouldMeldingForAppIdBeIgnored_WhenAppIsNotRegistered_ReturnsTrue()
    {
        // Arrange
        _domainConfiguration.AllowOnlyRegisteredApps.Returns(true);
        _subscriptionRepository
            .GetActiveAppRegistration(MessageSource.Altinn, "unregistered-app")
            .Returns((AppRegistration?)null);

        // Act
        var result = await _sut.ShouldMeldingForAppIdBeIgnored(
            MessageSource.Altinn,
            "unregistered-app"
        );

        // Assert
        result.ShouldBeTrue();
    }

    [Fact]
    public async Task ShouldMeldingForAppIdBeIgnored_WhenAppIsRegistered_ReturnsFalse()
    {
        // Arrange
        _domainConfiguration.AllowOnlyRegisteredApps.Returns(true);
        var appRegistration = TestData.CreateAltinnAppRegistration("registered-app");
        _subscriptionRepository
            .GetActiveAppRegistration(MessageSource.Altinn, "registered-app")
            .Returns(appRegistration);

        // Act
        var result = await _sut.ShouldMeldingForAppIdBeIgnored(
            MessageSource.Altinn,
            "registered-app"
        );

        // Assert
        result.ShouldBeFalse();
    }

    #endregion

    #region CreateSubscription Tests

    [Fact]
    public async Task CreateSubscription_WhenManifestUnchanged_SkipsRegistrationAndPersistence()
    {
        // Arrange
        var manifest = TestData.CreateConsumerManifest(
            "test-consumer",
            TestData.CreateAltinnAppRegistration("app-1"),
            TestData.CreateAltinnAppRegistration("app-2")
        );

        _subscriptionRepository.GetPersistedSubscription("test-consumer").Returns(manifest);

        // Act
        await _sut.CreateSubscription(manifest);

        // Assert - Nothing should happen when manifest is unchanged
        await _altinnRegistrationService
            .DidNotReceive()
            .RegisterAltinnApplication(Arg.Any<string>());
        await _subscriptionRepository
            .DidNotReceive()
            .CreateSubscription(Arg.Any<ConsumerManifest>());
        await _subscriptionRepository
            .DidNotReceive()
            .UpdateAltinnSubscriptionId(Arg.Any<Guid>(), Arg.Any<int>());
    }

    [Fact]
    public async Task CreateSubscription_WhenManifestChanged_DeletesOldAndCreatesNewSubscriptions()
    {
        // Arrange: Original manifest has 2 apps
        var originalApp1 = TestData.CreateAltinnAppRegistration("app-1");
        var originalApp2 = TestData.CreateAltinnAppRegistration("app-2");
        var originalManifest = TestData.CreateConsumerManifest(
            "test-consumer",
            originalApp1,
            originalApp2
        );

        // Changed manifest only has 1 app (app-1)
        var changedManifest = TestData.CreateConsumerManifest("test-consumer", originalApp1);

        // Existing subscriptions in the database (both already registered with Altinn)
        var existingConnection1 = TestData.CreateAltinnConnection(
            originalApp1.AppId,
            subscriptionId: 100
        );
        var existingConnection2 = TestData.CreateAltinnConnection(
            originalApp2.AppId,
            subscriptionId: 200
        );

        // New connection created for app-1 (not yet registered with Altinn)
        var newConnection1 = TestData.CreateAltinnConnection(originalApp1.AppId);

        _subscriptionRepository.GetPersistedSubscription("test-consumer").Returns(originalManifest);
        _subscriptionRepository
            .GetActiveAltinnSubscription(originalApp1.AppId)
            .Returns(existingConnection1);
        _subscriptionRepository
            .GetActiveAltinnSubscription(originalApp2.AppId)
            .Returns(existingConnection2);
        _subscriptionRepository
            .CreateSubscription(changedManifest)
            .Returns(new[] { newConnection1 });

        // Act
        await _sut.CreateSubscription(changedManifest);

        // Assert - Should unsubscribe from both old apps in Altinn
        await _altinnRegistrationService.Received(1).UnsubscribeAltinnApplication(100);
        await _altinnRegistrationService.Received(1).UnsubscribeAltinnApplication(200);

        // Assert - Should delete old subscription from database
        await _subscriptionRepository.Received(1).DeleteSubscription(originalManifest);

        // Assert - Should register only app-1 (the one in the new manifest)
        await _altinnRegistrationService.Received(1).RegisterAltinnApplication(originalApp1.AppId);
        await _altinnRegistrationService
            .DidNotReceive()
            .RegisterAltinnApplication(originalApp2.AppId);

        // Assert - Should create new subscription in database
        await _subscriptionRepository.Received(1).CreateSubscription(changedManifest);

        // Assert - Should update subscription ID for the new connection
        await _subscriptionRepository
            .Received(1)
            .UpdateAltinnSubscriptionId(newConnection1.InternalId, Arg.Any<int>());
    }

    [Fact]
    public async Task CreateSubscription_WithMultipleAltinnApps_RegistersAllAppsWithAltinn()
    {
        // Arrange
        var app1 = TestData.CreateAltinnAppRegistration("app-1");
        var app2 = TestData.CreateAltinnAppRegistration("app-2");
        var manifest = TestData.CreateConsumerManifest("new-consumer", app1, app2);

        // First connection needs Altinn registration (no subscriptionId yet)
        var connection1 = TestData.CreateAltinnConnection(app1.AppId);
        // Second connection already has Altinn subscription
        var connection2 = TestData.CreateAltinnConnection(app2.AppId, subscriptionId: 100);

        _subscriptionRepository
            .GetPersistedSubscription("new-consumer")
            .Returns((ConsumerManifest?)null);
        _subscriptionRepository
            .CreateSubscription(manifest)
            .Returns(new[] { connection1, connection2 });

        // Act
        await _sut.CreateSubscription(manifest);

        // Assert - Both apps should be registered with Altinn
        await _altinnRegistrationService.Received(1).RegisterAltinnApplication(app1.AppId);
        await _altinnRegistrationService.Received(1).RegisterAltinnApplication(app2.AppId);

        // Assert - Subscription created
        await _subscriptionRepository.Received(1).CreateSubscription(manifest);

        // Assert - Both subscription IDs should be updated
        await _subscriptionRepository
            .Received(1)
            .UpdateAltinnSubscriptionId(connection1.InternalId, Arg.Any<int>());
        await _subscriptionRepository
            .Received(1)
            .UpdateAltinnSubscriptionId(connection2.InternalId, Arg.Any<int>());
    }

    [Fact]
    public async Task CreateSubscription_WithApiAppsOnly_PersistsWithoutAltinnRegistration()
    {
        // Arrange
        var apiApp = TestData.CreateApiAppRegistration("api-app");
        var manifest = TestData.CreateConsumerManifest("api-consumer", apiApp);

        _subscriptionRepository
            .GetPersistedSubscription("api-consumer")
            .Returns((ConsumerManifest?)null);
        _subscriptionRepository
            .CreateSubscription(manifest)
            .Returns(Array.Empty<AltinnConnection>());

        // Act
        await _sut.CreateSubscription(manifest);

        // Assert - Should NOT call Altinn service for API-only apps
        await _altinnRegistrationService
            .DidNotReceive()
            .RegisterAltinnApplication(Arg.Any<string>());

        // Assert - Should persist subscription
        await _subscriptionRepository.Received(1).CreateSubscription(manifest);

        // Assert - No Altinn subscription IDs to update
        await _subscriptionRepository
            .DidNotReceive()
            .UpdateAltinnSubscriptionId(Arg.Any<Guid>(), Arg.Any<int>());
    }

    #endregion

    #region RetriggerAltinnValidation Tests

    [Fact]
    public async Task RetriggerAltinnValidation_WhenAltinnSubscriptionNotFound_ReturnsFalse()
    {
        // Arrange
        _altinnRegistrationService
            .GetAltinnRegistrationById(99)
            .Returns((AltinnEventsSubscription?)null);

        // Act
        var result = await _sut.RetriggerAltinnValidation(99);

        // Assert
        result.ShouldBeFalse();
        await _altinnRegistrationService
            .DidNotReceive()
            .RegisterAltinnApplication(Arg.Any<string>());
    }

    [Fact]
    public async Task RetriggerAltinnValidation_WhenAlreadyValidated_ReturnsWithoutReregistering()
    {
        // Arrange
        var validatedSubscription = new AltinnEventsSubscription
        {
            Id = 42,
            CallbackUrl = "https://example.com",
            SourceFilter = "",
            CreatedBy = "",
            Consumer = "",
            Created = DateTime.UtcNow,
            Validated = true,
        };
        _altinnRegistrationService.GetAltinnRegistrationById(42).Returns(validatedSubscription);

        // Act
        var result = await _sut.RetriggerAltinnValidation(42);

        // Assert
        result.ShouldBeTrue();
        await _subscriptionRepository
            .DidNotReceive()
            .GetAltinnConnectionByAltinnSubscriptionId(Arg.Any<int>());
        await _altinnRegistrationService
            .DidNotReceive()
            .RegisterAltinnApplication(Arg.Any<string>());
        await _subscriptionRepository
            .DidNotReceive()
            .UpdateAltinnSubscriptionId(Arg.Any<Guid>(), Arg.Any<int>());
    }

    [Fact]
    public async Task RetriggerAltinnValidation_WhenNotValidated_LooksUpConnectionAndReRegisters()
    {
        // Arrange
        var connection = TestData.CreateAltinnConnection("app-1", subscriptionId: 42);
        var unvalidatedSubscription = new AltinnEventsSubscription
        {
            Id = 42,
            CallbackUrl = "https://example.com",
            SourceFilter = "",
            CreatedBy = "",
            Consumer = "",
            Created = DateTime.UtcNow,
            Validated = false,
        };

        _altinnRegistrationService.GetAltinnRegistrationById(42).Returns(unvalidatedSubscription);
        _subscriptionRepository.GetAltinnConnectionByAltinnSubscriptionId(42).Returns(connection);

        // Act
        var result = await _sut.RetriggerAltinnValidation(42);

        // Assert
        result.ShouldBeTrue();
        await _altinnRegistrationService
            .DidNotReceive()
            .UnsubscribeAltinnApplication(Arg.Any<int>());
        await _altinnRegistrationService.Received(1).RegisterAltinnApplication("app-1");
        await _subscriptionRepository
            .Received(1)
            .UpdateAltinnSubscriptionId(connection.InternalId, Arg.Any<int>());
    }

    [Fact]
    public async Task RetriggerAltinnValidation_WhenNotValidated_AndConnectionNotFoundLocally_ReturnsFalse()
    {
        // Arrange
        var unvalidatedSubscription = new AltinnEventsSubscription
        {
            Id = 42,
            CallbackUrl = "https://example.com",
            SourceFilter = "",
            CreatedBy = "",
            Consumer = "",
            Created = DateTime.UtcNow,
            Validated = false,
        };

        _altinnRegistrationService.GetAltinnRegistrationById(42).Returns(unvalidatedSubscription);
        _subscriptionRepository
            .GetAltinnConnectionByAltinnSubscriptionId(42)
            .Returns((AltinnConnection?)null);

        // Act
        var result = await _sut.RetriggerAltinnValidation(42);

        // Assert
        result.ShouldBeFalse();
        await _altinnRegistrationService
            .DidNotReceive()
            .RegisterAltinnApplication(Arg.Any<string>());
    }

    [Fact]
    public async Task RetriggerAltinnValidation_DoesNotDeleteOrRecreateSubscription()
    {
        // Arrange
        var connection = TestData.CreateAltinnConnection("app-1", subscriptionId: 99);
        var unvalidatedSubscription = new AltinnEventsSubscription
        {
            Id = 99,
            CallbackUrl = "https://example.com",
            SourceFilter = "",
            CreatedBy = "",
            Consumer = "",
            Created = DateTime.UtcNow,
            Validated = false,
        };

        _altinnRegistrationService.GetAltinnRegistrationById(99).Returns(unvalidatedSubscription);
        _subscriptionRepository.GetAltinnConnectionByAltinnSubscriptionId(99).Returns(connection);

        // Act
        await _sut.RetriggerAltinnValidation(99);

        // Assert - internal subscription record must not be deleted or recreated
        await _subscriptionRepository
            .DidNotReceive()
            .DeleteSubscription(Arg.Any<ConsumerManifest>());
        await _subscriptionRepository
            .DidNotReceive()
            .CreateSubscription(Arg.Any<ConsumerManifest>());
    }

    #endregion

    #region DeleteSubscription Tests

    [Fact]
    public async Task DeleteSubscription_WhenConsumerExists_UnsubscribesAltinnDeletesSubscriptionAndGroup()
    {
        // Arrange
        var manifest = TestData.CreateConsumerManifest(
            "consumer",
            TestData.CreateAltinnAppRegistration("altinn-app"),
            TestData.CreateApiAppRegistration("api-app")
        );
        _subscriptionRepository.GetPersistedSubscription("consumer").Returns(manifest);
        _subscriptionRepository
            .GetActiveAltinnSubscription("altinn-app")
            .Returns(TestData.CreateAltinnConnection("altinn-app", subscriptionId: 7));
        _altinnRegistrationService.UnsubscribeAltinnApplication(7).Returns(true);

        // Act
        await _sut.DeleteSubscription(
            "consumer",
            force: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        await _altinnRegistrationService.Received(1).UnsubscribeAltinnApplication(7);
        await _subscriptionRepository.Received(1).DeleteSubscription(manifest);
        await _consumerGroupService
            .Received(1)
            .DeleteGroup("consumer", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSubscription_WhenAltinnSubscriptionIsAlreadyGone_ContinuesWithNextApp()
    {
        // Arrange: a retry after a partial failure, app-a was already unsubscribed in Altinn
        _domainConfiguration.RequireAltinnDeletionOnUnsubscribe.Returns(true);
        var manifest = TestData.CreateConsumerManifest(
            "consumer",
            TestData.CreateAltinnAppRegistration("app-a"),
            TestData.CreateAltinnAppRegistration("app-b")
        );
        _subscriptionRepository.GetPersistedSubscription("consumer").Returns(manifest);
        _subscriptionRepository
            .GetActiveAltinnSubscription("app-a")
            .Returns(TestData.CreateAltinnConnection("app-a", subscriptionId: 1));
        _subscriptionRepository
            .GetActiveAltinnSubscription("app-b")
            .Returns(TestData.CreateAltinnConnection("app-b", subscriptionId: 2));
        _altinnRegistrationService.UnsubscribeAltinnApplication(1).Returns(false);
        _altinnRegistrationService
            .GetAltinnRegistrationById(1)
            .Returns((AltinnEventsSubscription?)null);
        _altinnRegistrationService.UnsubscribeAltinnApplication(2).Returns(true);

        // Act
        await _sut.DeleteSubscription(
            "consumer",
            force: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        await _altinnRegistrationService.Received(1).UnsubscribeAltinnApplication(2);
        await _subscriptionRepository.Received(1).DeleteSubscription(manifest);
    }

    [Fact]
    public async Task DeleteSubscription_WhenAltinnUnsubscribeFailsAndSubscriptionStillExists_Throws()
    {
        // Arrange
        _domainConfiguration.RequireAltinnDeletionOnUnsubscribe.Returns(true);
        var manifest = TestData.CreateConsumerManifest(
            "consumer",
            TestData.CreateAltinnAppRegistration("app-a")
        );
        _subscriptionRepository.GetPersistedSubscription("consumer").Returns(manifest);
        _subscriptionRepository
            .GetActiveAltinnSubscription("app-a")
            .Returns(TestData.CreateAltinnConnection("app-a", subscriptionId: 1));
        _altinnRegistrationService.UnsubscribeAltinnApplication(1).Returns(false);
        _altinnRegistrationService
            .GetAltinnRegistrationById(1)
            .Returns(Substitute.For<AltinnEventsSubscription>());

        // Act & Assert
        await Should.ThrowAsync<ArgumentException>(() =>
            _sut.DeleteSubscription("consumer", force: false)
        );
        await _subscriptionRepository
            .DidNotReceive()
            .DeleteSubscription(Arg.Any<ConsumerManifest>());
    }

    [Fact]
    public async Task DeleteSubscription_WhenAltinnAppIsSharedWithOtherConsumer_KeepsAltinnSubscription()
    {
        // Arrange
        var manifest = TestData.CreateConsumerManifest(
            "consumer",
            TestData.CreateAltinnAppRegistration("shared-app")
        );
        _subscriptionRepository.GetPersistedSubscription("consumer").Returns(manifest);
        _subscriptionRepository
            .IsAppRegisteredByOtherConsumer(
                MessageSource.Altinn,
                "shared-app",
                "consumer",
                Arg.Any<CancellationToken>()
            )
            .Returns(true);

        // Act
        await _sut.DeleteSubscription(
            "consumer",
            force: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        await _altinnRegistrationService
            .DidNotReceive()
            .UnsubscribeAltinnApplication(Arg.Any<int>());
        await _subscriptionRepository.Received(1).DeleteSubscription(manifest);
    }

    [Fact]
    public async Task DeleteSubscription_WhenConsumerAndGroupDoNotExist_ThrowsNotFound()
    {
        // Act & Assert
        await Should.ThrowAsync<ConsumerNotFoundException>(() =>
            _sut.DeleteSubscription("unknown", force: false)
        );
    }

    [Fact]
    public async Task DeleteSubscription_WhenOnlyGroupExists_DeletesGroup()
    {
        // Arrange
        _consumerGroupService
            .GetGroupInfo("orphan", Arg.Any<CancellationToken>())
            .Returns(new ConsumerGroupInfo { Name = "orphan", PendingMessageCount = 0 });

        // Act
        await _sut.DeleteSubscription(
            "orphan",
            force: false,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        await _subscriptionRepository
            .DidNotReceive()
            .DeleteSubscription(Arg.Any<ConsumerManifest>());
        await _consumerGroupService.Received(1).DeleteGroup("orphan", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSubscription_WhenPendingMessagesAndNotForced_ThrowsConflictAndKeepsEverything()
    {
        // Arrange
        _subscriptionRepository
            .GetPersistedSubscription("consumer")
            .Returns(TestData.CreateConsumerManifest("consumer"));
        _consumerGroupService
            .GetGroupInfo("consumer", Arg.Any<CancellationToken>())
            .Returns(new ConsumerGroupInfo { Name = "consumer", PendingMessageCount = 3 });

        // Act & Assert
        await Should.ThrowAsync<ConsumerConflictException>(() =>
            _sut.DeleteSubscription("consumer", force: false)
        );
        await _subscriptionRepository
            .DidNotReceive()
            .DeleteSubscription(Arg.Any<ConsumerManifest>());
        await _consumerGroupService
            .DidNotReceive()
            .DeleteGroup(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSubscription_WhenPendingMessagesAndForced_Deletes()
    {
        // Arrange
        var manifest = TestData.CreateConsumerManifest("consumer");
        _subscriptionRepository.GetPersistedSubscription("consumer").Returns(manifest);
        _consumerGroupService
            .GetGroupInfo("consumer", Arg.Any<CancellationToken>())
            .Returns(new ConsumerGroupInfo { Name = "consumer", PendingMessageCount = 3 });

        // Act
        await _sut.DeleteSubscription(
            "consumer",
            force: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        await _subscriptionRepository.Received(1).DeleteSubscription(manifest);
        await _consumerGroupService
            .Received(1)
            .DeleteGroup("consumer", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSubscription_WhenDeadLettersAndNotForced_ThrowsConflictAndKeepsEverything()
    {
        // Arrange
        _subscriptionRepository
            .GetPersistedSubscription("consumer")
            .Returns(TestData.CreateConsumerManifest("consumer"));
        _consumerGroupService
            .GetGroupInfo("consumer", Arg.Any<CancellationToken>())
            .Returns(new ConsumerGroupInfo { Name = "consumer", PendingMessageCount = 0 });
        _consumerGroupService.CountDeadLetters("consumer", Arg.Any<CancellationToken>()).Returns(2);

        // Act & Assert
        var exception = await Should.ThrowAsync<ConsumerConflictException>(() =>
            _sut.DeleteSubscription("consumer", force: false)
        );
        exception.Message.ShouldContain("2 dead letter(s)");
        await _subscriptionRepository
            .DidNotReceive()
            .DeleteSubscription(Arg.Any<ConsumerManifest>());
        await _consumerGroupService
            .DidNotReceive()
            .DeleteGroup(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task DeleteSubscription_WhenOnlyDeadLettersExistAndForced_DeletesThem()
    {
        // Arrange
        _consumerGroupService.CountDeadLetters("orphan", Arg.Any<CancellationToken>()).Returns(2);

        // Act
        await _sut.DeleteSubscription(
            "orphan",
            force: true,
            cancellationToken: TestContext.Current.CancellationToken
        );

        // Assert
        await _consumerGroupService.Received(1).DeleteGroup("orphan", Arg.Any<CancellationToken>());
    }

    #endregion

    #region RenameSubscription Tests

    [Fact]
    public async Task RenameSubscription_WhenValid_CopiesGroupRenamesAndDeletesOldGroup()
    {
        // Arrange
        var manifest = TestData.CreateConsumerManifest(
            "old",
            TestData.CreateApiAppRegistration("api-app")
        );
        _subscriptionRepository.GetPersistedSubscription("old").Returns(manifest);

        // Act
        var result = await _sut.RenameSubscription(
            "old",
            "new",
            TestContext.Current.CancellationToken
        );

        // Assert
        result.ConsumerName.ShouldBe("new");
        result.AppRegistrations.ShouldBe(manifest.AppRegistrations);
        Received.InOrder(() =>
        {
            _consumerGroupService.CopyGroup("old", "new", Arg.Any<CancellationToken>());
            _consumerGroupService.RenameDeadLetterQueue("old", "new", Arg.Any<CancellationToken>());
            _subscriptionRepository.RenameSubscription("old", "new", Arg.Any<CancellationToken>());
            _consumerGroupService.DeleteGroup("old", Arg.Any<CancellationToken>());
        });
        await _altinnRegistrationService
            .DidNotReceive()
            .UnsubscribeAltinnApplication(Arg.Any<int>());
    }

    [Fact]
    public async Task RenameSubscription_WhenConsumerDoesNotExist_ThrowsNotFound()
    {
        await Should.ThrowAsync<ConsumerNotFoundException>(() =>
            _sut.RenameSubscription("old", "new")
        );
        await _consumerGroupService
            .DidNotReceive()
            .CopyGroup(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenameSubscription_WhenTargetGroupExists_ThrowsConflict()
    {
        // Arrange
        _subscriptionRepository
            .GetPersistedSubscription("old")
            .Returns(TestData.CreateConsumerManifest("old"));
        _consumerGroupService
            .GetGroupInfo("new", Arg.Any<CancellationToken>())
            .Returns(new ConsumerGroupInfo { Name = "new", PendingMessageCount = 0 });

        // Act & Assert
        await Should.ThrowAsync<ConsumerConflictException>(() =>
            _sut.RenameSubscription("old", "new")
        );
        await _consumerGroupService
            .DidNotReceive()
            .CopyGroup(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenameSubscription_WhenTargetSubscriptionExists_ThrowsConflict()
    {
        // Arrange
        _subscriptionRepository
            .GetPersistedSubscription("old")
            .Returns(TestData.CreateConsumerManifest("old"));
        _subscriptionRepository
            .GetPersistedSubscription("new")
            .Returns(TestData.CreateConsumerManifest("new"));

        // Act & Assert
        await Should.ThrowAsync<ConsumerConflictException>(() =>
            _sut.RenameSubscription("old", "new")
        );
    }

    [Fact]
    public async Task RenameSubscription_WhenDbRenameFails_RemovesCopiedGroupAndKeepsOldGroup()
    {
        // Arrange
        _subscriptionRepository
            .GetPersistedSubscription("old")
            .Returns(TestData.CreateConsumerManifest("old"));
        _subscriptionRepository
            .RenameSubscription("old", "new", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("db down")));

        // Act & Assert
        await Should.ThrowAsync<InvalidOperationException>(() =>
            _sut.RenameSubscription("old", "new")
        );
        Received.InOrder(() =>
        {
            _consumerGroupService.RenameDeadLetterQueue("old", "new", Arg.Any<CancellationToken>());
            _consumerGroupService.RenameDeadLetterQueue("new", "old", Arg.Any<CancellationToken>());
            _consumerGroupService.DeleteGroup("new", Arg.Any<CancellationToken>());
        });
        await _consumerGroupService
            .DidNotReceive()
            .DeleteGroup("old", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenameSubscription_WhenRenamingDeadLetterQueueFails_RemovesCopiedGroupOnly()
    {
        // Arrange
        _subscriptionRepository
            .GetPersistedSubscription("old")
            .Returns(TestData.CreateConsumerManifest("old"));
        _consumerGroupService
            .RenameDeadLetterQueue("old", "new", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(new InvalidOperationException("valkey down")));

        // Act & Assert
        await Should.ThrowAsync<InvalidOperationException>(() =>
            _sut.RenameSubscription("old", "new")
        );
        await _consumerGroupService
            .DidNotReceive()
            .RenameDeadLetterQueue("new", "old", Arg.Any<CancellationToken>());
        await _consumerGroupService.Received(1).DeleteGroup("new", Arg.Any<CancellationToken>());
        await _subscriptionRepository
            .DidNotReceive()
            .RenameSubscription(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenameSubscription_WhenTargetHasDeadLetters_ThrowsConflict()
    {
        // Arrange
        _subscriptionRepository
            .GetPersistedSubscription("old")
            .Returns(TestData.CreateConsumerManifest("old"));
        _consumerGroupService.CountDeadLetters("new", Arg.Any<CancellationToken>()).Returns(1);

        // Act & Assert
        await Should.ThrowAsync<ConsumerConflictException>(() =>
            _sut.RenameSubscription("old", "new")
        );
        await _consumerGroupService
            .DidNotReceive()
            .CopyGroup(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RenameSubscription_WhenNamesAreEqual_ThrowsArgumentException()
    {
        await Should.ThrowAsync<ArgumentException>(() => _sut.RenameSubscription("same", "same"));
    }

    #endregion
}
