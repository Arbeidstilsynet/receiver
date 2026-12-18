using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Implementation;
using Arbeidstilsynet.Receiver.Implementation.Migrations;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Shouldly;
using Valkey.Glide;

namespace Arbeidstilsynet.Receiver.Test;

public class ReceiverListenerTests
{
    [Fact]
    public void CheckIfConsumerManifestIsValid_WithEmptyAppRegistrations_ThrowsException()
    {
        //arrange
        var manifest = new ConsumerManifest
        {
            ConsumerName = "manifest-without-registrations",
            AppRegistrations = [],
        };
        //act
        var act = () => ReceiverListener.CheckIfConsumerManifestIsValid(manifest);

        //assert
        act.ShouldThrow<ArgumentException>();
    }

    [Fact]
    public void CheckIfConsumerManifestIsValid_WithInvalidAltinnApp_ThrowsException()
    {
        //arrange
        var manifest = new ConsumerManifest
        {
            ConsumerName = "manifest-without-registrations",
            AppRegistrations =
            [
                new AppRegistration { AppId = "dat/test", MessageSource = MessageSource.Altinn },
            ],
        };
        //act
        var act = () => ReceiverListener.CheckIfConsumerManifestIsValid(manifest);

        //assert
        act.ShouldThrow<ArgumentException>();
    }

    [Fact]
    public void CheckIfConsumerManifestIsValid_WithValidAltinnApp_DoesNotThrowException()
    {
        //arrange
        var manifest = new ConsumerManifest
        {
            ConsumerName = "manifest-without-registrations",
            AppRegistrations =
            [
                new AppRegistration { AppId = "test", MessageSource = MessageSource.Altinn },
            ],
        };
        //act
        var act = () => ReceiverListener.CheckIfConsumerManifestIsValid(manifest);

        //assert
        act.ShouldNotThrow();
    }

    [Fact]
    public async Task ExecuteAsync_WhenValkeyIsInitiallyUnavailable_RetriesUntilConnected()
    {
        //arrange
        var connectAttempts = 0;
        var valkey = Substitute.For<IValkeyConsumer>();
        var startedListening = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        valkey
            .ReadNewAsync(Arg.Any<ConsumerManifest>(), Arg.Any<int>())
            .Returns(_ =>
            {
                startedListening.TrySetResult();
                return new ReadBatch { Messages = [], HasMore = false };
            });
        using var provider = CreateServiceProvider(
            () =>
                ++connectAttempts <= 2
                    ? throw new InvalidOperationException("valkey unavailable")
                    : Substitute.For<IConnectionMultiplexer>(),
            valkey
        );
        var listener = CreateListener(provider);

        //act
        await listener.StartAsync(TestContext.Current.CancellationToken);
        await startedListening.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
        await listener.StopAsync(TestContext.Current.CancellationToken);

        //assert
        connectAttempts.ShouldBe(3);
        listener.ExecuteTask!.IsFaulted.ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_WhenStoppedDuringValkeyOutage_CompletesWithoutFaulting()
    {
        //arrange
        var valkey = Substitute.For<IValkeyConsumer>();
        using var provider = CreateServiceProvider(
            () => throw new InvalidOperationException("valkey unavailable"),
            valkey
        );
        var listener = CreateListener(provider);

        //act
        await listener.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await listener.StopAsync(TestContext.Current.CancellationToken);

        //assert
        listener.ExecuteTask!.IsCompletedSuccessfully.ShouldBeTrue();
        await valkey.DidNotReceive().ReadNewAsync(Arg.Any<ConsumerManifest>(), Arg.Any<int>());
    }

    [Fact]
    public async Task ExecuteAsync_WhenStartupMigrationFails_StillConsumes()
    {
        //arrange
        var valkey = Substitute.For<IValkeyConsumer>();
        var startedListening = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        valkey
            .ReadNewAsync(Arg.Any<ConsumerManifest>(), Arg.Any<int>())
            .Returns(_ =>
            {
                startedListening.TrySetResult();
                return new ReadBatch { Messages = [], HasMore = false };
            });
        var migration = Substitute.For<IConsumerStartupMigration>();
        migration
            .RunAsync(default!, default!)
            .ThrowsAsyncForAnyArgs(new InvalidOperationException("migration failed"));
        using var provider = CreateServiceProvider(
            () => Substitute.For<IConnectionMultiplexer>(),
            valkey,
            migration
        );
        var listener = CreateListener(provider);

        //act
        await listener.StartAsync(TestContext.Current.CancellationToken);
        await startedListening.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
        await listener.StopAsync(TestContext.Current.CancellationToken);

        //assert
        await migration.ReceivedWithAnyArgs(1).RunAsync(default!, default!);
        listener.ExecuteTask!.IsFaulted.ShouldBeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_WhenRegistrationFails_RetriesUntilRegistered()
    {
        //arrange
        var client = Substitute.For<IMeldingerClient>();
        var registered = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously
        );
        var attempts = 0;
        client
            .SubscribeConsumer(Arg.Any<ConsumerManifest>())
            .Returns(call =>
            {
                if (++attempts <= 2)
                {
                    throw new HttpRequestException("receiver unavailable");
                }
                registered.TrySetResult();
                return call.Arg<ConsumerManifest>();
            });
        using var provider = CreateServiceProvider(
            () => Substitute.For<IConnectionMultiplexer>(),
            Substitute.For<IValkeyConsumer>(),
            client: client
        );
        var listener = CreateListener(provider);

        //act
        await listener.StartAsync(TestContext.Current.CancellationToken);
        await registered.Task.WaitAsync(
            TimeSpan.FromSeconds(10),
            TestContext.Current.CancellationToken
        );
        await listener.StopAsync(TestContext.Current.CancellationToken);

        //assert
        attempts.ShouldBe(3);
        listener.ExecuteTask!.IsFaulted.ShouldBeFalse();
    }

    private static ReceiverListener CreateListener(ServiceProvider provider) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            provider.GetRequiredService<ValkeyConnection>()
        )
        {
            InitialConnectRetryDelay = TimeSpan.FromMilliseconds(10),
            MaxConnectRetryDelay = TimeSpan.FromMilliseconds(20),
            InitialSubscribeRetryDelay = TimeSpan.FromMilliseconds(10),
            MaxSubscribeRetryDelay = TimeSpan.FromMilliseconds(20),
        };

    private static ServiceProvider CreateServiceProvider(
        Func<IConnectionMultiplexer> connect,
        IValkeyConsumer valkey,
        IConsumerStartupMigration? migration = null,
        IMeldingerClient? client = null
    )
    {
        var consumer = Substitute.For<IMeldingerConsumer>();
        consumer.ConsumerManifest.Returns(
            new ConsumerManifest
            {
                ConsumerName = "test-consumer",
                AppRegistrations =
                [
                    new AppRegistration { AppId = "test", MessageSource = MessageSource.Altinn },
                ],
            }
        );

        valkey
            .ClaimRetriesAsync(
                Arg.Any<ConsumerManifest>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<string>(),
                Arg.Any<int>()
            )
            .Returns(
                new RetryBatch
                {
                    Messages = [],
                    DeliveryCounts = [],
                    NextCursor = StreamIds.Start,
                }
            );

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMetrics();
        services.AddSingleton<ApiMeters>();
        services.AddSingleton(_ => new ValkeyConnection(() => Task.FromResult(connect())));
        services.AddScoped(_ => valkey);
        services.AddScoped(_ => consumer);
        services.AddScoped(_ => client ?? Substitute.For<IMeldingerClient>());
        if (migration is not null)
        {
            services.AddScoped(_ => migration);
        }
        return services.BuildServiceProvider();
    }
}
