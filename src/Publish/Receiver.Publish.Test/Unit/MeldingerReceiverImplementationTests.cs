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
    public async Task ReadNew_WhenCalledWithNotificationForApp_ReturnsNotificationForFirstCall(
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
        var result = (await _valkeyConsumer.ReadNewAsync(consumerManifest, 10)).Messages;
        //assert
        result.ShouldNotBeEmpty();
        result.Values.First().ShouldBeEquivalentTo(testDto);

        var resultAfterNotificationWasAlreadyRetrieved = (
            await _valkeyConsumer.ReadNewAsync(consumerManifest, 10)
        ).Messages;
        resultAfterNotificationWasAlreadyRetrieved.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReadNew_WhenCalledWithNoNotificationsForApp_ReturnsEmptyAndIdWasAcknowledged()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding("non-existing-app-id"));
        //act
        var result = (await _valkeyConsumer.ReadNewAsync(consumerManifest, 10)).Messages;
        //assert
        result.ShouldBeEmpty();
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
    }

    [Fact]
    public async Task ReadNew_WhileStreamRetentionHoldsGroupCreationLock_CreatesGroupOnlyAfterRelease()
    {
        //arrange
        var consumerManifest = CreateManifest();
        var groupName = ValkeyConsumer.GetGroupName(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        await _testDatabase.StringSetAsync(IConstants.Stream.GroupCreationLockKey, "retention");
        try
        {
            //act
            var reading = _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
            await Task.Delay(TimeSpan.FromMilliseconds(500), TestContext.Current.CancellationToken);
            //assert
            reading.IsCompleted.ShouldBeFalse();
            (await GroupExists(groupName)).ShouldBeFalse();

            await _testDatabase.KeyDeleteAsync(IConstants.Stream.GroupCreationLockKey);
            await reading.WaitAsync(
                TimeSpan.FromSeconds(10),
                TestContext.Current.CancellationToken
            );
            (await GroupExists(groupName)).ShouldBeTrue();
        }
        finally
        {
            await _testDatabase.KeyDeleteAsync(IConstants.Stream.GroupCreationLockKey);
        }
    }

    private async Task<bool> GroupExists(string groupName) =>
        (await _testDatabase.StreamGroupInfoAsync(IConstants.Stream.StreamName)).Any(g =>
            g.Name == groupName
        );

    [Fact]
    public async Task ReadNew_WhenStreamContainsInvalidMessage_AcknowledgesItWithoutMovingToDeadLetterQueue()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await _testDatabase.StreamAddAsync(
            IConstants.Stream.StreamName,
            [new(IConstants.Stream.MessageKey, "not json")]
        );
        //act
        var result = (await _valkeyConsumer.ReadNewAsync(consumerManifest, 10)).Messages;
        //assert
        result.ShouldBeEmpty();
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
        (await _valkeyConsumer.CountDeadLettersAsync(consumerManifest)).ShouldBe(0);
    }

    [Fact]
    public async Task ReadNew_WhenCalledWithNotificationsForAppAndAckAfterwards_MakesNotificationNotAccessibleAnymore()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        //act
        var result = (await _valkeyConsumer.ReadNewAsync(consumerManifest, 10)).Messages;
        result.Count.ShouldBe(1);
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
        await _valkeyConsumer.AcknowledgeMessageAsync(consumerManifest, result.Keys.First());
        //assert
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
        (await _valkeyConsumer.GetDeadLettersAsync(consumerManifest)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AcknowledgeMessage_WhenCalledForAPendingMessage_ReturnsCorrectCount()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        var result = (await _valkeyConsumer.ReadNewAsync(consumerManifest, 10)).Messages;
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
    public async Task MoveToDeadLetterQueue_WhenCalledForPendingMessage_AcknowledgesAndAddsIt()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var melding = CreateMelding(consumerManifest);
        var messageId = await AddMelding(melding);
        await _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
        //act
        await _valkeyConsumer.MoveToDeadLetterQueueAsync(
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
        var deadLetters = await _valkeyConsumer.GetDeadLettersAsync(consumerManifest);
        deadLetters.Count.ShouldBe(1);
        deadLetters.Keys.ShouldNotContain(messageId);
        deadLetters.Values.Single().ShouldBeEquivalentTo(melding);
        (await _valkeyConsumer.CountDeadLettersAsync(consumerManifest)).ShouldBe(1);

        var entry = (
            await _testDatabase.StreamRangeAsync(
                IConstants.Stream.DeadLetterQueueName(consumerManifest.ConsumerName)
            )
        ).Single();
        entry[DeadLetterFields.OriginalId].ToString().ShouldBe(messageId);
        entry[DeadLetterFields.Attempts].ToString().ShouldBe("3");
        entry[DeadLetterFields.Reason].ToString().ShouldBe(DeadLetterReason.MaxAttempts);
        entry[DeadLetterFields.Error].ToString().ShouldBe("boom");
    }

    [Fact]
    public async Task ClaimRetries_WhenMessagesAreIdle_ReturnsThemWithIncrementedDeliveryCount()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var melding = CreateMelding(consumerManifest);
        var messageId = await AddMelding(melding);
        await _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        //act
        var result = await _valkeyConsumer.ClaimRetriesAsync(
            consumerManifest,
            TimeSpan.FromMilliseconds(10),
            StreamIds.Start,
            10
        );
        //assert
        result.Messages.Keys.ShouldBe([messageId]);
        result.Messages[messageId].ShouldBeEquivalentTo(melding);
        result.DeliveryCounts[messageId].ShouldBe(2);
        result.NextCursor.ShouldBe(StreamIds.Start);
    }

    [Fact]
    public async Task ClaimRetries_WhenMessagesAreNotIdleLongEnough_ReturnsNothing()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        await _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
        //act
        var result = await _valkeyConsumer.ClaimRetriesAsync(
            consumerManifest,
            TimeSpan.FromMinutes(1),
            StreamIds.Start,
            10
        );
        //assert
        result.Messages.ShouldBeEmpty();
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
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
        await AddDeadLetters(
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
        var deadLetters = await _valkeyConsumer.GetDeadLettersAsync(manifest);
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
            ? await redriver.RedriveDeadLetters()
            : await redriver.RedriveDeadLetters([selected.Key]);

        result.SuccessfulCount.ShouldBe(redriveAll ? count : 1);
        result.UnsuccessfulCount.ShouldBe(0);
        result.Failures.ShouldBeEmpty();
        await consumer.Received(1).ConsumeMelding(Arg.Is<Melding>(m => m.Id == selected.Value.Id));
        var expectedRemaining = redriveAll
            ? new Dictionary<string, Melding>()
            : deadLetters.Where(kvp => kvp.Key != selected.Key).ToDictionary();
        var remaining = await _valkeyConsumer.GetDeadLettersAsync(manifest);
        remaining.Keys.ShouldBe(expectedRemaining.Keys, ignoreOrder: true);
        (await _valkeyConsumer.CountDeadLettersAsync(manifest)).ShouldBe(expectedRemaining.Count);
    }

    [Fact]
    public async Task DeleteDeadLetters_WhenCalledWithKnownAndUnknownIds_DeletesOnlyKnownIds()
    {
        //arrange
        var manifest = CreateManifest();
        await AddDeadLetters(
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
        var id = (await _valkeyConsumer.GetDeadLettersAsync(manifest)).Keys.Single();
        //act
        var deleted = await _valkeyConsumer.DeleteDeadLettersAsync(manifest, [id, id, "0-42"]);
        //assert
        deleted.ShouldBe(1);
        (await _valkeyConsumer.CountDeadLettersAsync(manifest)).ShouldBe(0);
    }

    [Fact]
    public async Task ProcessNewAndRetries_WhenConsumerKeepsFailing_RetriesAndMovesToDeadLetterQueueAfterLastAttempt()
    {
        //arrange
        var manifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(manifest);
        var melding = CreateMelding(manifest);
        var messageId = await AddMelding(melding);
        var (consumer, services) = CreateFailingConsumer(manifest, melding);
        using var _ = services;
        // Long enough that the first read's retry pass does not pick up the fresh failure.
        var settings = new RetryPolicy(2, TimeSpan.FromMilliseconds(500));
        //act
        await ReadFromStream(consumer, services, settings);
        (await GetPendingEntryCount(manifest)).ShouldBe(1);
        (await _valkeyConsumer.CountDeadLettersAsync(manifest)).ShouldBe(0);
        await Task.Delay(600, TestContext.Current.CancellationToken);
        await ReadFromStream(consumer, services, settings);
        //assert
        await consumer.Received(2).ConsumeMelding(Arg.Is<Melding>(m => m.Id == melding.Id));
        (await GetPendingEntryCount(manifest)).ShouldBe(0);
        var entry = (
            await _testDatabase.StreamRangeAsync(
                IConstants.Stream.DeadLetterQueueName(manifest.ConsumerName)
            )
        ).Single();
        entry[DeadLetterFields.OriginalId].ToString().ShouldBe(messageId);
        entry[DeadLetterFields.Attempts].ToString().ShouldBe("2");
        entry[DeadLetterFields.Error].ToString().ShouldBe("boom");
    }

    [Fact]
    public async Task ProcessNewAndRetries_WhenPendingMessageExceededMaxAttempts_MovesToDeadLetterQueueWithoutConsuming()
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
            "crashed-consumer",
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
        (await _valkeyConsumer.GetDeadLettersAsync(manifest))
            .Values.Single()
            .ShouldBeEquivalentTo(melding);
    }

    [Fact]
    public async Task ProcessNewAndRetries_AcknowledgesEachMeldingBeforeReadingTheNext()
    {
        //arrange
        var manifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(manifest);
        await AddMelding(CreateMelding("other-consumers-app"));
        var meldinger = new[] { CreateMelding(manifest), CreateMelding(manifest) };
        foreach (var melding in meldinger)
        {
            await AddMelding(melding);
        }
        var pendingWhileConsuming = new List<long>();
        var consumer = Substitute.For<IMeldingerConsumer>();
        consumer.ConsumerManifest.Returns(manifest);
        consumer
            .ConsumeMelding(Arg.Any<Melding>())
            .Returns(async _ => pendingWhileConsuming.Add(await GetPendingEntryCount(manifest)));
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
        //act
        await ReadFromStream(consumer, services, new(3, TimeSpan.FromMinutes(1)));
        //assert
        pendingWhileConsuming.ShouldBe([1, 1]);
        (await GetPendingEntryCount(manifest)).ShouldBe(0);
    }

    private Task ReadFromStream(
        IMeldingerConsumer consumer,
        ServiceProvider services,
        RetryPolicy settings
    ) =>
        ReceiverListener.ProcessNewAndRetries(
            services.GetRequiredService<IServiceScopeFactory>(),
            consumer,
            _valkeyConsumer,
            settings,
            services.GetRequiredService<ApiMeters>(),
            NullLogger<ReceiverListener>.Instance,
            CancellationToken.None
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

    private Task AddDeadLetters(ConsumerManifest manifest, IEnumerable<DeadLetter> deadLetters) =>
        Task.WhenAll(
            deadLetters.Select(d =>
                _testDatabase.StreamAddAsync(
                    IConstants.Stream.DeadLetterQueueName(manifest.ConsumerName),
                    d.ToStreamEntry(DateTimeOffset.UtcNow.ToString("O"))
                )
            )
        );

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
