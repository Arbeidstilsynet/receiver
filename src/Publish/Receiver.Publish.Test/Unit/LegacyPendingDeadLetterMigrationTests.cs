using System.Text.Json;
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Adapters.Test.fixtures;
using Arbeidstilsynet.Receiver.Implementation;
using Arbeidstilsynet.Receiver.Implementation.Migrations;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Valkey.Glide;
using Xunit.Microsoft.DependencyInjection.Abstracts;

namespace Arbeidstilsynet.Receiver.Test;

public class LegacyPendingDeadLetterMigrationTests : TestBed<MeldingerReceiverFixture>
{
    private static readonly RetryPolicy ShortRetryPolicy = new(3, TimeSpan.FromMilliseconds(10));

    private readonly IValkeyConsumer _valkeyConsumer;
    private readonly ValkeyConnection _valkeyConnection;
    private readonly IDatabase _testDatabase;

    public LegacyPendingDeadLetterMigrationTests(
        ITestOutputHelper testOutputHelper,
        MeldingerReceiverFixture fixture
    )
        : base(testOutputHelper, fixture)
    {
        _valkeyConsumer = fixture.GetService<IValkeyConsumer>(testOutputHelper)!;
        _valkeyConnection = fixture.GetService<ValkeyConnection>(testOutputHelper)!;
        _testDatabase = _valkeyConnection.GetDatabaseAsync().GetAwaiter().GetResult();
    }

    [Fact]
    public async Task RunAsync_WhenCalledTwice_MovesIdlePendingMessagesOnlyOnce()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        var melding = CreateMelding(consumerManifest);
        var messageId = await AddMelding(melding);
        await _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var migration = CreateMigration(_valkeyConsumer);
        //act
        await migration.RunAsync(consumerManifest, ShortRetryPolicy);
        await AddMelding(CreateMelding(consumerManifest));
        await _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        await migration.RunAsync(consumerManifest, ShortRetryPolicy);
        //assert
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
        var deadLetters = await _valkeyConsumer.GetDeadLettersAsync(consumerManifest);
        deadLetters.Values.Single().ShouldBeEquivalentTo(melding);
        var entry = (
            await _testDatabase.StreamRangeAsync(
                IConstants.Stream.DeadLetterQueueName(consumerManifest.ConsumerName)
            )
        ).Single();
        entry[DeadLetterFields.OriginalId].ToString().ShouldBe(messageId);
        entry[DeadLetterFields.Attempts].ToString().ShouldBe("1");
        entry[DeadLetterFields.Reason].ToString().ShouldBe(DeadLetterReason.Migrated);
    }

    [Fact]
    public async Task RunAsync_WhenPendingMessagesAreNotIdle_LeavesThemPending()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        await _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
        //act
        await CreateMigration(_valkeyConsumer)
            .RunAsync(consumerManifest, new RetryPolicy(3, TimeSpan.FromMinutes(1)));
        //assert
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(1);
        (await _valkeyConsumer.CountDeadLettersAsync(consumerManifest)).ShouldBe(0);
    }

    [Fact]
    public async Task RunAsync_WhenMovingFails_IsRetriedOnTheNextRun()
    {
        //arrange
        var consumerManifest = CreateManifest();
        await CreateConsumerGroupAtStreamEnd(consumerManifest);
        await AddMelding(CreateMelding(consumerManifest));
        await _valkeyConsumer.ReadNewAsync(consumerManifest, 10);
        await Task.Delay(20, TestContext.Current.CancellationToken);
        var failingValkeyConsumer = Substitute.For<IValkeyConsumer>();
        failingValkeyConsumer
            .MoveToDeadLetterQueueAsync(default!, default!)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("valkey unavailable"));
        //act
        var failedRun = () =>
            CreateMigration(failingValkeyConsumer).RunAsync(consumerManifest, ShortRetryPolicy);
        await failedRun.ShouldThrowAsync<InvalidOperationException>();
        var migratedAfterFailure = await _testDatabase.KeyExistsAsync(
            IConstants.Stream.DeadLetterQueueMigratedKey(consumerManifest.ConsumerName)
        );
        await Task.Delay(20, TestContext.Current.CancellationToken);
        await CreateMigration(_valkeyConsumer).RunAsync(consumerManifest, ShortRetryPolicy);
        //assert
        migratedAfterFailure.ShouldBeFalse();
        (await GetPendingEntryCount(consumerManifest)).ShouldBe(0);
        (await _valkeyConsumer.CountDeadLettersAsync(consumerManifest)).ShouldBe(1);
    }

    private LegacyPendingDeadLetterMigration CreateMigration(IValkeyConsumer valkeyConsumer) =>
        new(
            _valkeyConnection,
            valkeyConsumer,
            NullLogger<LegacyPendingDeadLetterMigration>.Instance
        );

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
        new()
        {
            ApplicationId = manifest.AppRegistrations[0].AppId,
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
