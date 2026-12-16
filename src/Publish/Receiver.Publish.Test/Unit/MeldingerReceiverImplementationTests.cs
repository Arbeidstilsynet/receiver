using System.Text.Json;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Adapters.Test.fixtures;
using Arbeidstilsynet.Receiver.Implementation;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Valkey.Glide;
using Xunit.Microsoft.DependencyInjection.Abstracts;

namespace Arbeidstilsynet.Receiver.Test;

public class ValkeyConsumerTests : TestBed<MeldingerReceiverFixture>
{
    private IValkeyConsumer _valkeyConsumer;
    private IDatabase _testDatabase;

    public ValkeyConsumerTests(ITestOutputHelper testOutputHelper, MeldingerReceiverFixture fixture)
        : base(testOutputHelper, fixture)
    {
        _valkeyConsumer = fixture.GetService<IValkeyConsumer>(testOutputHelper)!;
        _testDatabase = fixture
            .GetService<ValkeyConnection>(testOutputHelper)!
            .GetDatabaseAsync()
            .GetAwaiter()
            .GetResult();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    public async Task GetNotifications_WhenCalledWithNotificationForApp_ReturnsNotificationForFirstCall(
        int existingMessageCount
    )
    {
        //arrange

        var testAppName = $"test-app-{Guid.NewGuid().ToString("n")[..8]}";
        var consumerManifest = new ConsumerManifest()
        {
            ConsumerName = $"consumer-{Guid.NewGuid().ToString("n")[..8]}",
            AppRegistrations =
            [
                new AppRegistration() { AppId = testAppName, MessageSource = MessageSource.Altinn },
            ],
        };
        for (var i = 0; i < existingMessageCount; i++)
        {
            await _testDatabase.StreamAddAsync(
                IConstants.Stream.StreamName,
                [new(IConstants.Stream.MessageKey, "{}")]
            );
        }
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var testDto = new Melding()
        {
            ApplicationId = testAppName,
            Id = Guid.NewGuid(),
            ReceivedAt = DateTime.Now,
            Source = MessageSource.Altinn,
        };
        await _testDatabase.StreamAddAsync(
            IConstants.Stream.StreamName,
            new NameValueEntry[]
            {
                new(IConstants.Stream.MessageKey, JsonSerializer.Serialize(testDto)),
            }
        );
        //act
        var result = await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        //assert
        result.ShouldNotBeEmpty();
        result.Values.First().ShouldBeEquivalentTo(testDto);

        var resultAfterNotificationWasAlreadyRetrieved =
            await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        resultAfterNotificationWasAlreadyRetrieved.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetNotifications_WhenCalledWithNoNotificationsForApp_ReturnsEmptyAndIdWasAcknowledged()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding("non-existing-app-id"));
        //act
        var result = await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        //assert
        result.ShouldBeEmpty();
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
    }

    [Fact]
    public async Task GetNotifications_WhenStreamContainsInvalidMessage_AcknowledgesItWithoutDeadLettering()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await _testDatabase.StreamAddAsync(
            IConstants.Stream.StreamName,
            [new(IConstants.Stream.MessageKey, "not json")]
        );
        //act
        var result = await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        //assert
        result.ShouldBeEmpty();
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
        (await _valkeyConsumer.GetPendingMessageCountAsync(consumerManifest)).ShouldBe(0);
    }

    [Fact]
    public async Task GetNotifications_WhenCalledWithNotificationsForAppAndAckAfterwards_MakesNotificationNotAccessibleAnymore()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        //act
        var result = await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        result.Count.ShouldBe(1);
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
        await _valkeyConsumer.AcknowledgeMessageAsync(consumerManifest, result.Keys.First());
        //assert
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
        (await _valkeyConsumer.GetPendingMessagesAsync(consumerManifest)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AcknowledgeMessage_WhenCalledForAPendingMessage_ReturnsCorrectCount()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        var result = await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        //act
        var ackCount = await _valkeyConsumer.AcknowledgeMessageAsync(
            consumerManifest,
            result.Keys.First()
        );
        //assert
        ackCount.ShouldBe(1);
    }

    [Fact]
    public async Task AcknowledgeMessage_WhenCalledForANotYetReadMessage_ReturnsCorrectCount()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var messageId = await AddMelding(CreateMelding(consumerManifest));
        //act
        var ackCount = await _valkeyConsumer.AcknowledgeMessageAsync(consumerManifest, messageId);
        //assert
        ackCount.ShouldBe(0);
    }

    [Fact]
    public async Task DeadLetter_WhenCalledForPendingMessage_MovesItToTheConsumersDeadLetterStream()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var melding = CreateMelding(consumerManifest);
        var messageId = await AddMelding(melding);
        await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        //act
        await _valkeyConsumer.DeadLetterAsync(
            consumerManifest,
            [
                new DeadLetter
                {
                    OriginalId = messageId,
                    Payload = JsonSerializer.Serialize(melding),
                    Attempts = 3,
                    Reason = DeadLetterReason.MaxAttempts,
                    Error = "boom",
                },
            ]
        );
        //assert
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
        var deadLetters = await _valkeyConsumer.GetPendingMessagesAsync(consumerManifest);
        deadLetters.Count.ShouldBe(1);
        deadLetters.Keys.ShouldNotContain(messageId);
        deadLetters.Values.Single().ShouldBeEquivalentTo(melding);
        (await _valkeyConsumer.GetPendingMessageCountAsync(consumerManifest)).ShouldBe(1);

        var entry = (
            await _testDatabase.StreamRangeAsync(
                IConstants.Stream.DeadLetterStreamName(consumerManifest.ConsumerName)
            )
        ).Single();
        entry[DeadLetterFields.OriginalId].ToString().ShouldBe(messageId);
        entry[DeadLetterFields.Attempts].ToString().ShouldBe("3");
        entry[DeadLetterFields.Reason].ToString().ShouldBe(DeadLetterReason.MaxAttempts);
        entry[DeadLetterFields.Error].ToString().ShouldBe("boom");
    }

    [Fact]
    public async Task ReclaimPendingMessages_WhenMessagesAreIdle_ReturnsThemWithIncrementedDeliveryCount()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var melding = CreateMelding(consumerManifest);
        var messageId = await AddMelding(melding);
        await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        //act
        var result = await _valkeyConsumer.ReclaimPendingMessagesAsync(
            consumerManifest,
            TimeSpan.FromMilliseconds(10),
            StreamIds.Start
        );
        //assert
        result.Messages.Keys.ShouldBe([messageId]);
        result.Messages[messageId].ShouldBeEquivalentTo(melding);
        result.DeliveryCounts[messageId].ShouldBe(2);
        result.NextStartId.ShouldBe(StreamIds.Start);
    }

    [Fact]
    public async Task ReclaimPendingMessages_WhenMessagesAreNotIdleLongEnough_ReturnsNothing()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        //act
        var result = await _valkeyConsumer.ReclaimPendingMessagesAsync(
            consumerManifest,
            TimeSpan.FromMinutes(1),
            StreamIds.Start
        );
        //assert
        result.Messages.ShouldBeEmpty();
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
    }

    [Fact]
    public async Task MigratePendingToDeadLetter_WhenCalledTwice_MovesIdlePendingMessagesOnlyOnce()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var melding = CreateMelding(consumerManifest);
        var messageId = await AddMelding(melding);
        await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        //act
        var firstRun = await _valkeyConsumer.MigratePendingToDeadLetterAsync(
            consumerManifest,
            TimeSpan.FromMilliseconds(10)
        );
        await AddMelding(CreateMelding(consumerManifest));
        await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var secondRun = await _valkeyConsumer.MigratePendingToDeadLetterAsync(
            consumerManifest,
            TimeSpan.FromMilliseconds(10)
        );
        //assert
        firstRun.ShouldBe(1);
        secondRun.ShouldBe(0);
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
        var deadLetters = await _valkeyConsumer.GetPendingMessagesAsync(consumerManifest);
        deadLetters.Values.Single().ShouldBeEquivalentTo(melding);
        var entry = (
            await _testDatabase.StreamRangeAsync(
                IConstants.Stream.DeadLetterStreamName(consumerManifest.ConsumerName)
            )
        ).Single();
        entry[DeadLetterFields.OriginalId].ToString().ShouldBe(messageId);
        entry[DeadLetterFields.Attempts].ToString().ShouldBe("1");
        entry[DeadLetterFields.Reason].ToString().ShouldBe(DeadLetterReason.Migrated);
    }

    [Fact]
    public async Task MigratePendingToDeadLetter_WhenPendingMessagesAreNotIdle_LeavesThemPending()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        await _valkeyConsumer.GetNotificationsAsync(consumerManifest);
        //act
        var moved = await _valkeyConsumer.MigratePendingToDeadLetterAsync(
            consumerManifest,
            TimeSpan.FromMinutes(1)
        );
        //assert
        moved.ShouldBe(0);
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
        (await _valkeyConsumer.GetPendingMessageCountAsync(consumerManifest)).ShouldBe(0);
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(1001, false)]
    [InlineData(21, true)]
    public async Task Redrive_WithManyDeadLetters_FindsAndDeletesRequestedMessages(
        int count,
        bool redriveAll
    )
    {
        var manifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(manifest);
        var meldinger = Enumerable.Range(0, count).Select(_ => CreateMelding(manifest)).ToList();
        await _valkeyConsumer.DeadLetterAsync(
            manifest,
            meldinger
                .Select(m => new DeadLetter
                {
                    OriginalId = "0-1",
                    Payload = JsonSerializer.Serialize(m),
                    Attempts = 3,
                    Reason = DeadLetterReason.MaxAttempts,
                })
                .ToList()
        );
        var deadLetters = await _valkeyConsumer.GetPendingMessagesAsync(manifest);
        deadLetters.Count.ShouldBe(count);

        var consumer = Substitute.For<IMeldingerConsumer>();
        consumer.ConsumerManifest.Returns(manifest);
        var client = Substitute.For<IMeldingerClient>();
        foreach (var melding in meldinger)
        {
            client.GetMelding(melding.Id).Returns(melding);
        }
        using var services = new ServiceCollection()
            .AddMetrics()
            .AddSingleton<ApiMeters>()
            .AddScoped<IMeldingerClient>(_ => client)
            .BuildServiceProvider();
        var redriver = new MeldingerRedriver(
            services.GetRequiredService<IServiceScopeFactory>(),
            _valkeyConsumer,
            consumer,
            services.GetRequiredService<ApiMeters>(),
            NullLogger<MeldingerRedriver>.Instance
        );
        var selected = deadLetters.Last();

        var result = redriveAll
            ? await redriver.RedrivePendingMessages()
            : await redriver.RedrivePendingMessages([selected.Key]);

        result.SuccessfulCount.ShouldBe(redriveAll ? count : 1);
        result.UnsuccessfulCount.ShouldBe(0);
        result.RedriveExceptions.ShouldBeEmpty();
        await consumer.Received(1).ConsumeMelding(Arg.Is<Melding>(m => m.Id == selected.Value.Id));
        var expectedRemaining = redriveAll
            ? new Dictionary<string, Melding>()
            : deadLetters.Where(kvp => kvp.Key != selected.Key).ToDictionary();
        var remaining = await _valkeyConsumer.GetPendingMessagesAsync(manifest);
        remaining.Keys.ShouldBe(expectedRemaining.Keys, ignoreOrder: true);
        (await _valkeyConsumer.GetPendingMessageCountAsync(manifest)).ShouldBe(
            expectedRemaining.Count
        );
    }

    [Fact]
    public async Task DeleteDeadLetters_WhenCalledWithKnownAndUnknownIds_DeletesOnlyKnownIds()
    {
        //arrange
        var manifest = CreateManifest();
        await _valkeyConsumer.DeadLetterAsync(
            manifest,
            [
                new DeadLetter
                {
                    OriginalId = "0-1",
                    Payload = JsonSerializer.Serialize(CreateMelding(manifest)),
                    Attempts = 3,
                    Reason = DeadLetterReason.MaxAttempts,
                },
            ]
        );
        var id = (await _valkeyConsumer.GetPendingMessagesAsync(manifest)).Keys.Single();
        //act
        var deleted = await _valkeyConsumer.DeleteDeadLettersAsync(manifest, [id, id, "0-42"]);
        //assert
        deleted.ShouldBe(1);
        (await _valkeyConsumer.GetPendingMessageCountAsync(manifest)).ShouldBe(0);
    }

    [Fact]
    public async Task ReadFromStream_WhenConsumerKeepsFailing_RetriesAndDeadLettersOnLastAttempt()
    {
        //arrange
        var manifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(manifest);
        var melding = CreateMelding(manifest);
        var messageId = await AddMelding(melding);
        var (consumer, services) = CreateFailingConsumer(manifest, melding);
        using var _ = services;
        // Long enough that the first read's retry pass does not pick up the fresh failure.
        var settings = new DeliverySettings(2, TimeSpan.FromMilliseconds(500));
        //act
        await ReadFromStream(consumer, services, settings);
        (await GetPendingEntryCount(manifest)).ShouldBe(1);
        (await _valkeyConsumer.GetPendingMessageCountAsync(manifest)).ShouldBe(0);
        await Task.Delay(600, TestContext.Current.CancellationToken);
        await ReadFromStream(consumer, services, settings);
        //assert
        await consumer.Received(2).ConsumeMelding(Arg.Is<Melding>(m => m.Id == melding.Id));
        (await GetPendingEntryCount(manifest)).ShouldBe(0);
        var entry = (
            await _testDatabase.StreamRangeAsync(
                IConstants.Stream.DeadLetterStreamName(manifest.ConsumerName)
            )
        ).Single();
        entry[DeadLetterFields.OriginalId].ToString().ShouldBe(messageId);
        entry[DeadLetterFields.Attempts].ToString().ShouldBe("2");
        entry[DeadLetterFields.Error].ToString().ShouldBe("boom");
    }

    [Fact]
    public async Task ReadFromStream_WhenPendingMessageExceededMaxAttempts_DeadLettersWithoutConsuming()
    {
        //arrange
        var manifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(manifest);
        var melding = CreateMelding(manifest);
        await AddMelding(melding);
        // Simulates a consumer that crashed while handling the (only) attempt.
        await _testDatabase.StreamReadGroupAsync(
            IConstants.Stream.StreamName,
            manifest.ConsumerName,
            "consumer_1",
            StreamPosition.UndeliveredMessages
        );
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var (consumer, services) = CreateFailingConsumer(manifest, melding);
        using var _ = services;
        //act
        await ReadFromStream(consumer, services, new(1, TimeSpan.FromMilliseconds(10)));
        //assert
        await consumer.DidNotReceive().ConsumeMelding(Arg.Any<Melding>());
        (await GetPendingEntryCount(manifest)).ShouldBe(0);
        (await _valkeyConsumer.GetPendingMessagesAsync(manifest))
            .Values.Single()
            .ShouldBeEquivalentTo(melding);
    }

    private Task ReadFromStream(
        IMeldingerConsumer consumer,
        ServiceProvider services,
        DeliverySettings settings
    ) =>
        ReceiverListener.ReadFromStreamAndTriggerConsumer(
            services.GetRequiredService<IServiceScopeFactory>(),
            consumer,
            _valkeyConsumer,
            settings,
            services.GetRequiredService<ApiMeters>(),
            NullLogger<ReceiverListener>.Instance
        );

    private static (IMeldingerConsumer, ServiceProvider) CreateFailingConsumer(
        ConsumerManifest manifest,
        Melding melding
    )
    {
        var consumer = Substitute.For<IMeldingerConsumer>();
        consumer.ConsumerManifest.Returns(manifest);
        consumer
            .ConsumeMelding(Arg.Any<Melding>())
            .Returns(Task.FromException(new InvalidOperationException("boom")));
        var client = Substitute.For<IMeldingerClient>();
        client.GetMelding(melding.Id).Returns(melding);
        var services = new ServiceCollection()
            .AddMetrics()
            .AddSingleton<ApiMeters>()
            .AddScoped<IMeldingerClient>(_ => client)
            .BuildServiceProvider();
        return (consumer, services);
    }

    private static ConsumerManifest CreateManifest() =>
        new()
        {
            ConsumerName = $"consumer-{Guid.NewGuid():n}",
            AppRegistrations =
            [
                new AppRegistration
                {
                    AppId = $"test-app-{Guid.NewGuid():n}",
                    MessageSource = MessageSource.Altinn,
                },
            ],
        };

    private static Melding CreateMelding(ConsumerManifest manifest) =>
        CreateMelding(manifest.AppRegistrations[0].AppId);

    private static Melding CreateMelding(string appId) =>
        new()
        {
            ApplicationId = appId,
            Id = Guid.NewGuid(),
            ReceivedAt = DateTime.UtcNow,
            Source = MessageSource.Altinn,
        };

    private async Task<string> AddMelding(Melding melding) =>
        (
            await _testDatabase.StreamAddAsync(
                IConstants.Stream.StreamName,
                [new(IConstants.Stream.MessageKey, JsonSerializer.Serialize(melding))]
            )
        ).ToString();

    private async Task<long> GetPendingEntryCount(ConsumerManifest manifest) =>
        (
            await _testDatabase.StreamPendingAsync(
                IConstants.Stream.StreamName,
                manifest.ConsumerName
            )
        ).PendingMessageCount;

    private Task CreateConsumerGroupAtStreamEnd(ConsumerManifest manifest) =>
        _testDatabase.StreamCreateConsumerGroupAsync(
            IConstants.Stream.StreamName,
            manifest.ConsumerName,
            "$",
            createStream: true
        );
}
