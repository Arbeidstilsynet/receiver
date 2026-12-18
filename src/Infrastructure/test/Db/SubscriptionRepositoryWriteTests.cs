using Arbeidstilsynet.Common.TestExtensions.Snapshots;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;
using Shouldly;
using Xunit.Microsoft.DependencyInjection.Abstracts;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.Db;

public class SubscriptionRepositoryWriteTests : TestBed<InfrastructureAdapterWriteTestFixtureWithDb>
{
    private readonly ISubscriptionsRepository _subscriptionRepository;

    private readonly SnapshotSettings _snapshotSettings = new SnapshotSettings()
        .UseDirectory("Snapshots")
        .IncludeDefaultValues();

    public SubscriptionRepositoryWriteTests(
        ITestOutputHelper testOutputHelper,
        InfrastructureAdapterWriteTestFixtureWithDb fixtureWithDb
    )
        : base(testOutputHelper, fixtureWithDb)
    {
        _subscriptionRepository = fixtureWithDb.GetService<ISubscriptionsRepository>(
            testOutputHelper
        )!;
    }

    [Fact]
    public async Task CreateSubscription_WhenCalledWithoutAnyAppRegistrations_ReturnsConsumerManifestWithoutRegistrations()
    {
        //arrange
        var newConsumer = new ConsumerManifest
        {
            ConsumerName = "a-new-dummy-consumer",
            AppRegistrations = [],
        };
        //act
        await _subscriptionRepository.DeleteSubscription(newConsumer);
        try
        {
            await _subscriptionRepository.CreateSubscription(newConsumer);
            //assert
            await Snapshot.Verify(
                await _subscriptionRepository.GetPersistedSubscription(newConsumer.ConsumerName),
                _snapshotSettings
            );
        }
        finally
        {
            await _subscriptionRepository.DeleteSubscription(newConsumer);
        }
    }

    [Fact]
    public async Task CreateSubscription_WhenCalledWithAppRegistrations_ReturnsConsumerManifestWithRegistrations()
    {
        //arrange
        var newConsumer = new ConsumerManifest
        {
            ConsumerName = "a-new-consumer",
            AppRegistrations =
            [
                new AppRegistration { AppId = "app-1", MessageSource = MessageSource.Altinn },
                new AppRegistration { AppId = "app-2", MessageSource = MessageSource.Api },
            ],
        };
        //act
        await _subscriptionRepository.DeleteSubscription(newConsumer);
        try
        {
            await _subscriptionRepository.CreateSubscription(newConsumer);
            //assert
            await Snapshot.Verify(
                await _subscriptionRepository.GetPersistedSubscription(newConsumer.ConsumerName),
                _snapshotSettings
            );
        }
        finally
        {
            await _subscriptionRepository.DeleteSubscription(newConsumer);
        }
    }

    [Fact]
    public async Task UpdateAltinnSubscriptionId_WhenCalledWithNewSubscriptionId_UpdatesAltinnEntity()
    {
        //arrange
        var newAltinnSubscriptionId = 123454321;

        var consumerName = $"test-consumer-{Guid.NewGuid():N}";
        var altinnAppId = $"test-altinn-app-{Guid.NewGuid():N}";
        var newConsumer = new ConsumerManifest
        {
            ConsumerName = consumerName,
            AppRegistrations =
            [
                new AppRegistration { AppId = altinnAppId, MessageSource = MessageSource.Altinn },
            ],
        };

        try
        {
            await _subscriptionRepository.CreateSubscription(newConsumer);

            var existing = await _subscriptionRepository.GetActiveAltinnSubscription(altinnAppId);
            existing.ShouldNotBeNull();
            existing.Registration.Value.ShouldNotBe(
                new ActiveRegistration(newAltinnSubscriptionId)
            );

            //act
            await _subscriptionRepository.UpdateAltinnSubscriptionId(
                existing.InternalId,
                newAltinnSubscriptionId
            );

            //assert
            (
                await _subscriptionRepository.GetActiveAltinnSubscription(altinnAppId)
            )?.Registration.Value.ShouldBe(new ActiveRegistration(newAltinnSubscriptionId));
        }
        finally
        {
            await _subscriptionRepository.DeleteSubscription(newConsumer);
        }
    }

    [Fact]
    public async Task DeleteSubscription_WhenCalledWithExistingConsumerManifest_DeletesAll()
    {
        //arrange

        var consumerName = $"test-consumer-{Guid.NewGuid():N}";
        var altinnAppId = $"test-altinn-app-{Guid.NewGuid():N}";
        var apiAppId = $"test-api-app-{Guid.NewGuid():N}";
        var newConsumer = new ConsumerManifest
        {
            ConsumerName = consumerName,
            AppRegistrations =
            [
                new AppRegistration { AppId = altinnAppId, MessageSource = MessageSource.Altinn },
                new AppRegistration { AppId = apiAppId, MessageSource = MessageSource.Api },
            ],
        };

        await _subscriptionRepository.CreateSubscription(newConsumer);

        var persistedBeforeDelete = await _subscriptionRepository.GetPersistedSubscription(
            newConsumer.ConsumerName
        );
        persistedBeforeDelete.ShouldNotBeNull();

        var activeAltinnBeforeDelete = await _subscriptionRepository.GetActiveAltinnSubscription(
            altinnAppId
        );
        activeAltinnBeforeDelete.ShouldNotBeNull();
        //act
        await _subscriptionRepository.DeleteSubscription(newConsumer);
        //assert
        var persistedAfterDelete = await _subscriptionRepository.GetPersistedSubscription(
            newConsumer.ConsumerName
        );
        persistedAfterDelete.ShouldBeNull();

        var activeAltinnAfterDelete = await _subscriptionRepository.GetActiveAltinnSubscription(
            altinnAppId
        );
        activeAltinnAfterDelete.ShouldBeNull();
    }

    [Fact]
    public async Task DeleteSubscription_WhenCalledWithNonExistingConsumerManifest_DoesNothing()
    {
        //arrange

        //act
        var act = () =>
            _subscriptionRepository.DeleteSubscription(
                new ConsumerManifest { ConsumerName = "not-existing-consumer" }
            );
        //assert
        await act.ShouldNotThrowAsync();
    }

    [Fact]
    public async Task RenameSubscription_WhenCalled_MovesRegistrationsToNewName()
    {
        //arrange
        var oldName = $"test-consumer-{Guid.NewGuid():N}";
        var newName = $"test-consumer-{Guid.NewGuid():N}";
        var altinnAppId = $"test-altinn-app-{Guid.NewGuid():N}";
        var apiAppId = $"test-api-app-{Guid.NewGuid():N}";
        var consumer = new ConsumerManifest
        {
            ConsumerName = oldName,
            AppRegistrations =
            [
                new AppRegistration { AppId = altinnAppId, MessageSource = MessageSource.Altinn },
                new AppRegistration { AppId = apiAppId, MessageSource = MessageSource.Api },
            ],
        };
        var created = (await _subscriptionRepository.CreateSubscription(consumer)).Single();
        await _subscriptionRepository.UpdateAltinnSubscriptionId(created.InternalId, 4242);

        try
        {
            //act
            await _subscriptionRepository.RenameSubscription(
                oldName,
                newName,
                TestContext.Current.CancellationToken
            );

            //assert
            (await _subscriptionRepository.GetPersistedSubscription(oldName)).ShouldBeNull();
            var renamed = await _subscriptionRepository.GetPersistedSubscription(newName);
            renamed.ShouldNotBeNull();
            renamed.AppRegistrations.Count.ShouldBe(2);
            (
                await _subscriptionRepository.GetActiveAltinnSubscription(altinnAppId)
            )!.Registration.Value.ShouldBe(new ActiveRegistration(4242));
        }
        finally
        {
            await _subscriptionRepository.DeleteSubscription(consumer);
            await _subscriptionRepository.DeleteSubscription(
                consumer with
                {
                    ConsumerName = newName,
                }
            );
        }
    }

    [Fact]
    public async Task IsAppRegisteredByOtherConsumer_ReturnsWhetherAnotherConsumerUsesTheApp()
    {
        //arrange
        var sharedApp = $"test-altinn-app-{Guid.NewGuid():N}";
        var exclusiveApp = $"test-altinn-app-{Guid.NewGuid():N}";
        var first = new ConsumerManifest
        {
            ConsumerName = $"test-consumer-{Guid.NewGuid():N}",
            AppRegistrations =
            [
                new AppRegistration { AppId = sharedApp, MessageSource = MessageSource.Altinn },
                new AppRegistration { AppId = exclusiveApp, MessageSource = MessageSource.Altinn },
            ],
        };
        var second = new ConsumerManifest
        {
            ConsumerName = $"test-consumer-{Guid.NewGuid():N}",
            AppRegistrations =
            [
                new AppRegistration { AppId = sharedApp, MessageSource = MessageSource.Altinn },
            ],
        };
        await _subscriptionRepository.CreateSubscription(first);
        await _subscriptionRepository.CreateSubscription(second);

        try
        {
            //act & assert
            (
                await _subscriptionRepository.IsAppRegisteredByOtherConsumer(
                    MessageSource.Altinn,
                    sharedApp,
                    first.ConsumerName,
                    TestContext.Current.CancellationToken
                )
            ).ShouldBeTrue();
            (
                await _subscriptionRepository.IsAppRegisteredByOtherConsumer(
                    MessageSource.Altinn,
                    exclusiveApp,
                    first.ConsumerName,
                    TestContext.Current.CancellationToken
                )
            ).ShouldBeFalse();
            (
                await _subscriptionRepository.IsAppRegisteredByOtherConsumer(
                    MessageSource.Api,
                    sharedApp,
                    first.ConsumerName,
                    TestContext.Current.CancellationToken
                )
            ).ShouldBeFalse();
        }
        finally
        {
            await _subscriptionRepository.DeleteSubscription(first);
            await _subscriptionRepository.DeleteSubscription(second);
        }
    }
}
