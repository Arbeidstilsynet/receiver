using Arbeidstilsynet.MeldingerReceiver.Domain.Logic.DependencyInjection;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure.Dto;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;

namespace Arbeidstilsynet.MeldingerReceiver.Domain.Logic.Test;

public class StreamRetentionServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 3, 0, 0, TimeSpan.Zero);

    private readonly IConsumerGroupService _consumerGroupService =
        Substitute.For<IConsumerGroupService>();
    private readonly IDistributedLock _distributedLock = Substitute.For<IDistributedLock>();
    private readonly IAsyncDisposable _lockHandle = Substitute.For<IAsyncDisposable>();

    public StreamRetentionServiceTests()
    {
        _distributedLock
            .Acquire(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(_lockHandle);
        _consumerGroupService
            .TrimAcknowledged(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .Returns(new StreamTrimResult { DeletedCount = 3, BlockingConsumerGroups = ["a"] });
    }

    private StreamRetentionService CreateSut(TimeSpan? retention)
    {
        var configuration = Substitute.For<DomainConfiguration>();
        configuration.StreamRetention.Returns(retention);
        var timeProvider = Substitute.For<TimeProvider>();
        timeProvider.GetUtcNow().Returns(Now);
        return new StreamRetentionService(
            _consumerGroupService,
            _distributedLock,
            Options.Create(configuration),
            timeProvider,
            NullLogger<StreamRetentionService>.Instance
        );
    }

    [Fact]
    public async Task ApplyRetention_TrimsEntriesOlderThanRetentionWhileHoldingTheSubscriptionsLock()
    {
        // Act
        var result = await CreateSut(TimeSpan.FromDays(90))
            .ApplyRetention(TestContext.Current.CancellationToken);

        // Assert
        result.ShouldNotBeNull();
        result.DeletedCount.ShouldBe(3);
        result.BlockingConsumerGroups.ShouldBe(["a"]);
        Received.InOrder(() =>
        {
            _distributedLock.Acquire(
                DistributedLockNames.Subscriptions,
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
            _consumerGroupService.TrimAcknowledged(
                Now - TimeSpan.FromDays(90),
                Arg.Any<CancellationToken>()
            );
            _lockHandle.DisposeAsync();
        });
    }

    [Fact]
    public async Task ApplyRetention_WhenLockIsBusy_SkipsTheRun()
    {
        // Arrange
        _distributedLock
            .Acquire(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new TimeoutException());

        // Act
        var result = await CreateSut(TimeSpan.FromDays(90))
            .ApplyRetention(TestContext.Current.CancellationToken);

        // Assert
        result.ShouldBeNull();
        await _consumerGroupService
            .DidNotReceiveWithAnyArgs()
            .TrimAcknowledged(default, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ApplyRetention_WhenTrimFails_ReleasesTheLock()
    {
        // Arrange
        _consumerGroupService
            .TrimAcknowledged(Arg.Any<DateTimeOffset>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException());

        // Act
        await Should.ThrowAsync<InvalidOperationException>(() =>
            CreateSut(TimeSpan.FromDays(90)).ApplyRetention(TestContext.Current.CancellationToken)
        );

        // Assert
        await _lockHandle.Received(1).DisposeAsync();
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    public async Task ApplyRetention_WhenDisabled_DoesNothing(int? retentionDays)
    {
        // Act
        var result = await CreateSut(retentionDays is { } days ? TimeSpan.FromDays(days) : null)
            .ApplyRetention(TestContext.Current.CancellationToken);

        // Assert
        result.ShouldBeNull();
        await _distributedLock
            .DidNotReceiveWithAnyArgs()
            .Acquire(default!, default, TestContext.Current.CancellationToken);
        await _consumerGroupService
            .DidNotReceiveWithAnyArgs()
            .TrimAcknowledged(default, TestContext.Current.CancellationToken);
    }
}
